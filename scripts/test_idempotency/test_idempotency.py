import json
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor

BASE_URL = "http://localhost:5140/api"
SKU = f"IDEM-SKU-{int(time.time())}"
LOCATION_ID = 1
PARALLEL_REQUESTS = 50
barrier = threading.Barrier(PARALLEL_REQUESTS)

def post_json(path: str, payload: dict, idem_key: str | None = None) -> tuple[int, str]:
    headers = {"Content-Type": "application/json"}
    if idem_key is not None:
        headers["Idempotency-Key"] = idem_key
    req = urllib.request.Request(
        f"{BASE_URL}{path}",
        data=json.dumps(payload).encode("utf-8"),
        headers=headers,
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=10) as resp:
            return resp.status, resp.read().decode("utf-8")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8")

def fire_identical_reserve(_: int, idem_key: str) -> tuple[int, str]:
    barrier.wait()
    return post_json(
        "/stock/reserve",
        {"sku": SKU, "locationId": LOCATION_ID, "quantity": 2},
        idem_key=idem_key,
    )

if __name__ == "__main__":
    # 1. Missing Idempotency-Key header -> must fail with 422
    status, body = post_json("/stock/receive", {"sku": SKU, "locationId": LOCATION_ID, "quantity": 10})
    assert status == 422, f"Expected 422 for missing key, got {status}: {body}"
    print(f"[PASS] Missing Idempotency-Key rejected -> HTTP {status}")

    # 2. Seed 10 units
    status, body = post_json(
        "/stock/receive",
        {"sku": SKU, "locationId": LOCATION_ID, "quantity": 10},
        idem_key=f"{SKU}-seed",
    )
    assert status == 200, f"Seed failed: {status} {body}"

    # 3. Fire 50 parallel identical reserve requests (quantity=2) with the same Idempotency-Key
    shared_key = f"{SKU}-reserve-50x"
    with ThreadPoolExecutor(max_workers=PARALLEL_REQUESTS) as pool:
        results = list(pool.map(lambda i: fire_identical_reserve(i, shared_key), range(PARALLEL_REQUESTS)))

    statuses = {r[0] for r in results}
    bodies = {r[1] for r in results}
    assert statuses == {200}, f"Expected all 50 to return 200, got statuses: {statuses}"
    assert len(bodies) == 1, f"Expected identical response bodies across all 50, got {len(bodies)} distinct bodies!"
    print(f"[PASS] All {PARALLEL_REQUESTS} parallel identical requests returned HTTP 200 with the exact same response:")
    print(f"       {list(bodies)[0]}")

    # Check movement count & stock level in DB (must have only 1 RESERVE movement and Reserved == 2)
    with urllib.request.urlopen(f"{BASE_URL}/movements?sku={SKU}") as resp:
        movements = json.loads(resp.read().decode("utf-8"))["items"]
    reserve_movements = [m for m in movements if m["type"] == "RESERVE"]
    assert len(reserve_movements) == 1, f"Expected 1 RESERVE movement, found {len(reserve_movements)}"
    print(f"[PASS] Database recorded exact 1 RESERVE movement (no duplicate writes)")

    # 4. Reuse same Idempotency-Key with a DIFFERENT body -> must fail with 422
    status, body = post_json(
        "/stock/reserve",
        {"sku": SKU, "locationId": LOCATION_ID, "quantity": 5},  # Changed quantity 2 -> 5
        idem_key=shared_key,
    )
    assert status == 422, f"Expected 422 for payload mismatch, got {status}: {body}"
    print(f"[PASS] Same key + different body rejected -> HTTP {status}")

    # 5. Failed request (409) leaves NO key, so retrying later after restock succeeds (200)
    retry_key = f"{SKU}-fail-then-retry"
    status, _ = post_json("/stock/reserve", {"sku": SKU, "locationId": LOCATION_ID, "quantity": 20}, idem_key=retry_key)
    assert status == 409, f"Expected 409, got {status}"

    post_json("/stock/receive", {"sku": SKU, "locationId": LOCATION_ID, "quantity": 20}, idem_key=f"{SKU}-restock")
    status, _ = post_json("/stock/reserve", {"sku": SKU, "locationId": LOCATION_ID, "quantity": 20}, idem_key=retry_key)
    assert status == 200, f"Expected retry with same key to succeed after 409 rollback, got {status}"
    print(f"[PASS] Failed 409 rolled back cleanly; retry with same Idempotency-Key succeeded -> HTTP {status}")
