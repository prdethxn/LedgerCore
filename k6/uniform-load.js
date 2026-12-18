import http from 'k6/http';
import { check } from 'k6';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5140/api';
const SKU_COUNT = 500;

export const options = {
  vus: 50,
  duration: '20s',
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(95)<250'],
  },
};

export function setup() {
  const prefix = `UNIFORM-${Date.now()}`;
  for (let i = 0; i < SKU_COUNT; i++) {
    const sku = `${prefix}-${i}`;
    const res = http.post(
      `${BASE_URL}/stock/receive`,
      JSON.stringify({ sku, locationId: 1, quantity: 10000 }),
      {
        headers: {
          'Content-Type': 'application/json',
          'Idempotency-Key': `${sku}-seed`,
        },
      }
    );
    if (res.status !== 200) {
      throw new Error(`Failed seeding ${sku}: ${res.status} ${res.body}`);
    }
  }
  return { prefix };
}

export default function (data) {
  // Snpread traffic evenly across all 500 SKUs
  const skuIndex = Math.floor(Math.random() * SKU_COUNT);
  const sku = `${data.prefix}-${skuIndex}`;
  const idemKey = `${data.prefix}-vu${__VU}-iter${__ITER}`;

  const res = http.post(
    `${BASE_URL}/stock/reserve`,
    JSON.stringify({ sku, locationId: 1, quantity: 1 }),
    {
      headers: {
        'Content-Type': 'application/json',
        'Idempotency-Key': idemKey,
      },
    }
  );

  check(res, {
    'status is 200 or 409': (r) => r.status === 200 || r.status === 409,
  });
}

