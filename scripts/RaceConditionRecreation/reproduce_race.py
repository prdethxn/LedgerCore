import json
import threading
import time
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor
from collections import Counter

"""200 simultaneous requests will ask to reserve stock for a SKU which has limited supply.
used for race condition detection during early development"""

BASE_URL = "http://localhost:5140/api/stock"
SKU = f"RACE-SKU-{int(time.time())}"  # Unique SKU each run so results are clean
LOCATION_ID = 1
INITIAL_STOCK = 10
PARALLEL_REQUESTS = 200




barrier = threading.Barrier(PARALLEL_REQUESTS)

#send HTTP request with JSON payload
def post_json(path: str, payload: dict) -> tuple[int, str]:
    req = urllib.request.Request(
        f"{BASE_URL}{path}",
        data=json.dumps(payload).encode("utf-8"),
        headers={"Content-Type": "application/json"},
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout= 10) as resp:
            return resp.status, resp.read().decode("utf-8")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8") 

def attempt_reserver(_: int) -> int:
    #Hold all 200 threads at the staring line, so they hit the API simultaneously
    barrier.wait()
    status, _ = post_json(
        "/reserve",
        {"sku": SKU, "locationId": LOCATION_ID, "quantity": 1},
        )
    return status 

if __name__ == "__main__":
    #Seed SKU with exact initial stock
    status, body = post_json(
        "/receive",
        {"sku": SKU, "locationId": LOCATION_ID, "quantity": INITIAL_STOCK},
    )
    print(f"Seeded {SKU} with {INITIAL_STOCK} units -> HTTP {status}")

    #Launch 200 parallel reserve requests, where quantity = 1
    with ThreadPoolExecutor(max_workers=PARALLEL_REQUESTS) as pool:
        statuses = list(pool.map(attempt_reserver, range(PARALLEL_REQUESTS)))

        counts = Counter(statuses)
        succeeded = counts[200]
        conflicts = counts[409]
        server_errors = counts[500]

    #Check final sotck in state DB
    with urllib.request.urlopen(f"{BASE_URL}/{SKU}") as resp:
        final_stock = json.loads(resp.read().decode("utf-8"))

    print(f"\n--- Results ({PARALLEL_REQUESTS} concurrent requests for 1 unit each) ---")
    print(f"200 OK (Succeeded):       {succeeded}  (Expected max: {INITIAL_STOCK})")
    print(f"409 Conflict:             {conflicts}")
    print(f"500 Concurrency Crashes:  {server_errors}")
    print(f"Final DB State:           {json.dumps(final_stock)}")




