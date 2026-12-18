import json
import statistics
from pathlib import Path

RESULTS_DIR = Path("k6/results")
STRATEGIES = ["Pessimistic", "Optimistic"]
SCENARIOS = [
    ("uniform-load", "Uniform Load (500 SKUs, 50 VUs, 20s)"),
    ("hot-sku-load", "Hot-SKU Skewed Load (3 SKUs, 50 VUs, 20s)"),
    ("read-heavy-history", "Read-Heavy History (90% Keyset Reads / 10% Writes, 50 VUs, 20s)"),
]

def load_run_metrics(path: Path) -> dict:
    with open(path) as f:
        data = json.load(f)["metrics"]

    dur = data["http_req_duration"]
    reqs = data["http_reqs"]
    failed = data.get("http_req_failed", {"value": 0.0})

    return {
        "rps": reqs["rate"],
        "p50": dur["med"],
        "p95": dur["p(95)"],
        "p99": dur.get("p(99)", dur["max"]),
        "err_pct": failed["value"] * 100.0,
    }

if __name__ == "__main__":
    specs = (RESULTS_DIR / "machine-specs.txt").read_text().strip()

    print("## Phase 5 Benchmark Report (Median of 3 Runs)\n")
    print("### Test Environment & Machine Specs")
    print("```text")
    print(specs)
    print("Npgsql Pool: Max Pool Size=200 (API, PostgreSQL, and k6 running on single local machine)")
    print("```\n")

    print("### Performance Comparison (Median Across 3 Runs per Scenario)\n")
    print("| Scenario | Strategy | Throughput (req/s) | p50 Latency | p95 Latency | p99 / Max | Error Rate |")
    print("| :--- | :--- | :---: | :---: | :---: | :---: | :---: |")

    for slug, label in SCENARIOS:
        for strategy in STRATEGIES:
            runs = [
                load_run_metrics(RESULTS_DIR / f"{strategy}_{slug}_run{r}.json")
                for r in (1, 2, 3)
            ]
            med_rps = statistics.median(r["rps"] for r in runs)
            med_p50 = statistics.median(r["p50"] for r in runs)
            med_p95 = statistics.median(r["p95"] for r in runs)
            med_p99 = statistics.median(r["p99"] for r in runs)
            med_err = statistics.median(r["err_pct"] for r in runs)

            print(
                f"| {label} | **{strategy}** | {med_rps:.1f} req/s | {med_p50:.2f} ms | "
                f"**{med_p95:.2f} ms** | {med_p99:.2f} ms | {med_err:.2f}% |"
            )

