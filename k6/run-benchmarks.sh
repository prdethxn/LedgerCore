# 1. Runs 10 second warmup
# 2. For each concurrency strategy (optimistic, pessimistic), boots the API in release mode for each of the k6 scenario files.
# 3. Calls summarise python file to compute median across 3 runs. Used to benchmark for README
#!/usr/bin/env bash
#!/usr/bin/env bash
set -euo pipefail

CONTAINER="postgres-db"
API_DIR="LedgerCoreAPI"
RESULTS_DIR="k6/results"
API_URL="http://127.0.0.1:5140"
mkdir -p "$RESULTS_DIR"

CONN_STR=$(python3 -c '
import json, os, re
for path in ["LedgerCoreAPI/appsettings.Development.json", "LedgerCoreAPI/appsettings.json"]:
    if os.path.exists(path):
        with open(path) as f:
            cs = json.load(f).get("ConnectionStrings", {}).get("DefaultConnection")
            if cs:
                print(cs)
                raise SystemExit(0)
if os.path.exists("docker-compose.yml"):
    txt = open("docker-compose.yml").read()
    u = re.search(r"POSTGRES_USER:\s*(\S+)", txt)
    p = re.search(r"POSTGRES_PASSWORD:\s*(\S+)", txt)
    d = re.search(r"POSTGRES_DB:\s*(\S+)", txt)
    if u and p and d:
        print(f"Host=localhost;Port=5432;Database={d.group(1)};Username={u.group(1)};Password={p.group(1)}")
')

DB_USER=$(echo "$CONN_STR" | sed -n 's/.*Username=\([^;]*\).*/\1/p')
DB_PASS=$(echo "$CONN_STR" | sed -n 's/.*Password=\([^;]*\).*/\1/p')
DB_NAME=$(echo "$CONN_STR" | sed -n 's/.*Database=\([^;]*\).*/\1/p')
BENCH_CONN_STR="${CONN_STR};Maximum Pool Size=200;Timeout=30"

reset_db() {
  docker exec -e PGPASSWORD="$DB_PASS" "$CONTAINER" \
    psql -U "$DB_USER" -d "$DB_NAME" -q -c \
    "TRUNCATE TABLE movements, stock_levels, idempotency_keys RESTART IDENTITY CASCADE;"
}

reconcile_db() {
  local mismatches
  mismatches=$(docker exec -e PGPASSWORD="$DB_PASS" "$CONTAINER" \
    psql -U "$DB_USER" -d "$DB_NAME" -t -A -c '
      SELECT COUNT(*)
      FROM stock_levels s
      LEFT JOIN (
        SELECT "Sku", "LocationId", SUM("Delta") AS sum_delta, SUM("ReservedDelta") AS sum_res
        FROM movements
        GROUP BY "Sku", "LocationId"
      ) m ON s."Sku" = m."Sku" AND s."LocationId" = m."LocationId"
      WHERE s."OnHand" != COALESCE(m.sum_delta, 0)
         OR s."Reserved" != COALESCE(m.sum_res, 0);
    ')
  if [ "$mismatches" != "0" ]; then
    echo "[FAIL] Reconciliation mismatch detected! ($mismatches rows out of sync)"
    exit 1
  fi
  echo "  [RECONCILE OK] 0 ledger mismatches"
}

stop_api() {
  lsof -ti:5140 | xargs kill -9 2>/dev/null || true
}

start_api() {
  local strategy="$1"
  stop_api
  echo "Starting LedgerCoreAPI in Release mode (Strategy: $strategy)..."
  (
    cd "$API_DIR"
    ConcurrencyStrategy="$strategy" \
    ASPNETCORE_ENVIRONMENT="Production" \
    ConnectionStrings__DefaultConnection="$BENCH_CONN_STR" \
    dotnet run -c Release --no-launch-profile --urls "$API_URL" > "../$RESULTS_DIR/api-${strategy}.log" 2>&1
  ) &

  for _ in {1..30}; do
    if curl -s "${API_URL}/api/debug/retries" >/dev/null 2>&1; then
      return 0
    fi
    sleep 0.5
  done
  echo "[ERROR] API failed to boot. Check $RESULTS_DIR/api-${strategy}.log"
  exit 1
}

trap stop_api EXIT

{
  echo "CPU: $(sysctl -n machdep.cpu.brand_string)"
  echo "Cores: $(sysctl -n hw.ncpu)"
  echo "RAM: $(( $(sysctl -n hw.memsize) / 1024 / 1024 / 1024 )) GB"
  echo "OS: macOS $(sw_vers -productVersion)"
  echo ".NET SDK: $(dotnet --version)"
  echo "PostgreSQL: $(docker exec "$CONTAINER" postgres --version)"
  echo "k6: $(k6 version)"
} > "$RESULTS_DIR/machine-specs.txt"

echo "=== Running Warm-Up (10s) ==="
start_api "Pessimistic"
reset_db
k6 run --no-thresholds --vus 25 --duration 10s k6/hot-sku-load.js >/dev/null
reconcile_db

SCENARIOS=("uniform-load" "hot-sku-load" "read-heavy-history")
STRATEGIES=("Pessimistic" "Optimistic")

for strategy in "${STRATEGIES[@]}"; do
  start_api "$strategy"
  for scenario in "${SCENARIOS[@]}"; do
    for run in 1 2 3; do
      echo "=== Strategy: $strategy | Scenario: $scenario | Run $run/3 ==="
      reset_db
      k6 run \
        --no-thresholds \
        --summary-export "$RESULTS_DIR/${strategy}_${scenario}_run${run}.json" \
        "k6/${scenario}.js"
      reconcile_db
    done
  done
done

stop_api
python3 k6/summarize.py | tee "$RESULTS_DIR/benchmark-report.md"
