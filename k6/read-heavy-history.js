import http from 'k6/http';
import { check } from 'k6';

const BASE_URL = __ENV.BASE_URL || 'http://localhost:5140/api';

export const options = {
  vus: 50,
  duration: '20s',
  thresholds: {
    http_req_failed: ['rate<0.01'],
    http_req_duration: ['p(95)<150'],
  },
};

export function setup() {
  const sku = `HISTORY-${Date.now()}`;
  // Seed initial stock and 250 reserve movements so keyset pagination has deep history to scan
  http.post(
    `${BASE_URL}/stock/receive`,
    JSON.stringify({ sku, locationId: 1, quantity: 50000 }),
    {
      headers: {
        'Content-Type': 'application/json',
        'Idempotency-Key': `${sku}-seed`,
      },
    }
  );

  for (let i = 0; i < 250; i++) {
    http.post(
      `${BASE_URL}/stock/reserve`,
      JSON.stringify({ sku, locationId: 1, quantity: 1 }),
      {
        headers: {
          'Content-Type': 'application/json',
          'Idempotency-Key': `${sku}-init-res-${i}`,
        },
      }
    );
  }

  return { sku };
}

export default function (data) {
  // 90% reads (keyset paginated history + stock lookup), 10% concurrent writes
  if (Math.random() < 0.9) {
    const page1 = http.get(`${BASE_URL}/movements?sku=${data.sku}&limit=50`);
    check(page1, { 'page 1 status 200': (r) => r.status === 200 });

    const body = page1.json();
    if (body && body.hasMore && body.nextCursor) {
      const { afterCreatedAt, afterId } = body.nextCursor;
      const page2 = http.get(
        `${BASE_URL}/movements?sku=${data.sku}&limit=50&afterCreatedAt=${encodeURIComponent(afterCreatedAt)}&afterId=${afterId}`
      );
      check(page2, { 'page 2 status 200': (r) => r.status === 200 });
    }
  } else {
    const idemKey = `${data.sku}-write-vu${__VU}-iter${__ITER}`;
    const writeRes = http.post(
      `${BASE_URL}/stock/reserve`,
      JSON.stringify({ sku: data.sku, locationId: 1, quantity: 1 }),
      {
        headers: {
          'Content-Type': 'application/json',
          'Idempotency-Key': idemKey,
        },
      }
    );
    check(writeRes, { 'write status 200': (r) => r.status === 200 });
  }
}

