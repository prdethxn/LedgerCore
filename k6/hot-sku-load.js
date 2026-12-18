import http from 'k6/http';
import { check } from 'k6';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5140/api';
const HOT_SKU_COUNT = 3;

// Treat  200 OK and 409 Conflict (out of stock) as valid domain responses
http.setResponseCallback(http.expectedStatuses(200, 409));

export const options = {
  vus: 50,
  duration: '20s',
  thresholds: {
    http_req_failed: ['rate<0.01'],
  },
};

export function setup() {
  const prefix = `HOT-${Date.now()}`;
  for (let i = 0; i < HOT_SKU_COUNT; i++) {
    const sku = `${prefix}-${i}`;
    const res = http.post(
      `${BASE_URL}/stock/receive`,
      JSON.stringify({ sku, locationId: 1, quantity: 50000 }),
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
  // All 50 VUs target only 3 hot SKUs simultaneously. This is high contention
  const skuIndex = Math.floor(Math.random() * HOT_SKU_COUNT);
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

