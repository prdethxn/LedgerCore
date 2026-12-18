## Phase 5 Benchmark Report (Median of 3 Runs)

### Test Environment & Machine Specs
```text
CPU: Apple M1 Pro
Cores: 10
RAM: 16 GB
OS: macOS 27.2.1
.NET SDK: 10.0.301
PostgreSQL: postgres (PostgreSQL) 18.7 (Debian 18.7-1.pgdg13+5)
k6: k6 v2.4.0 (commit/devel, go1.27.4, darwin/arm64)
Npgsql Pool: Max Pool Size=200 (API, PostgreSQL, and k6 running on single local machine)
```

### Performance Comparison (Median Across 3 Runs per Scenario)

| Scenario | Strategy | Throughput (req/s) | p50 Latency | p95 Latency | p99 / Max | Error Rate |
| :--- | :--- | :---: | :---: | :---: | :---: | :---: |
| Uniform Load (500 SKUs, 50 VUs, 20s) | **Pessimistic** | 1940.2 req/s | 22.15 ms | **33.03 ms** | 84.42 ms | 0.00% |
| Uniform Load (500 SKUs, 50 VUs, 20s) | **Optimistic** | 1835.5 req/s | 22.20 ms | **43.54 ms** | 212.31 ms | 0.00% |
| Hot-SKU Skewed Load (3 SKUs, 50 VUs, 20s) | **Pessimistic** | 554.8 req/s | 23.38 ms | **418.62 ms** | 2358.05 ms | 0.00% |
| Hot-SKU Skewed Load (3 SKUs, 50 VUs, 20s) | **Optimistic** | 332.6 req/s | 33.13 ms | **784.51 ms** | 1698.07 ms | 1.44% |
| Read-Heavy History (90% Keyset Reads / 10% Writes, 50 VUs, 20s) | **Pessimistic** | 2743.2 req/s | 1.08 ms | **16.05 ms** | 2821.75 ms | 0.00% |
| Read-Heavy History (90% Keyset Reads / 10% Writes, 50 VUs, 20s) | **Optimistic** | 1701.0 req/s | 1.19 ms | **12.39 ms** | 2125.97 ms | 0.47% |
