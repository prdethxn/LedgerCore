import json
import threading
import time
import urllib.error
import urllib.request
from collections import Counter
from concurrent.futures import ThreadPoolExecutor

BASE_URL = "http://localhost:5140/api/stock"
SKU = f"DEADLOCK-SKU-{int(time.time())}"
INITIAL_PER_LOCATION = 500
OPPOSING_TRANSFERS = 200  # 100 from Loc 1 -> 2, and 100 from Loc 2 -> 1

barrier = threading.Barrier(OPPOSING_TRANSFERS)

def post_json(path: str, payload: dict, idem_key: str) -> tuple[int, str]:
    req = urllib.request.Request(
        f"{BASE_URL}{path}",
        data=json.dumps(payload).encode("utf-8"),
        headers={
            "Content-Type": "application/json",
            "Idempotency-Key": idem_key,
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status, resp.read().decode("utf-8")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8")

def run_opposing_transfer(index: int) -> tuple[int, str]:
    # Even threads transfer Loc 1 -> Loc 2; Odd threads transfer Loc 2 -> Loc 1
    if index % 2 == 0:
        from_loc, to_loc = 1, 2
    else:
        from_loc, to_loc = 2, 1

    barrier.wait()
    return post_json(
        "/transfer",
        {
            "sku": SKU,
            "fromLocationId": from_loc,
            "toLocationId": to_loc,
            "quantity": 1,
        },
        idem_key=f"{SKU}-tx-{index}",
    )

if __name__ == "__main__":
    # 1. Seed 500 units at Location 1 and 500 units at Location 2 (Total = 1,000)
    for loc in (1, 2):
        status, body = post_json(
            "/receive",
            {"sku": SKU, "locationId": loc, "quantity": INITIAL_PER_LOCATION},
            idem_key=f"{SKU}-seed-loc-{loc}",
        )
        assert status == 200, f"Failed seeding location {loc}: {status} {body}"

    print(f"Seeded {SKU}: {INITIAL_PER_LOCATION} at Loc 1, {INITIAL_PER_LOCATION} at Loc 2 (Total: {INITIAL_PER_LOCATION * 2})")

    # 2. Fire 200 opposing transfers (100 Loc 1->2, 100 Loc 2->1) simultaneously
    with ThreadPoolExecutor(max_workers=OPPOSING_TRANSFERS) as pool:
        results = list(pool.map(run_opposing_transfer, range(OPPOSING_TRANSFERS)))

    statuses = Counter(r[0] for r in results)
    errors = [r[1] for r in results if r[0] != 200]

    # 3. Verify final stock conservation across both locations
    with urllib.request.urlopen(f"{BASE_URL}/{SKU}") as resp:
        final_stock = json.loads(resp.read().decode("utf-8"))

    print(f"\n--- Results ({OPPOSING_TRANSFERS} simultaneous opposing transfers) ---")
    print(f"200 OK (Succeeded): {statuses[200]} / {OPPOSING_TRANSFERS}")
    print(f"500 Deadlock/Error: {statuses[500]}")
    if errors:
        print(f"Sample Error:       {errors[0]}")
    print(f"Final DB State:     {json.dumps(final_stock)}")

    assert statuses[200] == OPPOSING_TRANSFERS, "Not all opposing transfers succeeded!"
    assert final_stock["totalOnHand"] == INITIAL_PER_LOCATION * 2, "Total stock changed during transfers!"
    print("\n[PASS] All 200 opposing transfers completed with zero deadlocks and exact stock conservation!")
