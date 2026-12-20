# LedgerCore
[![CI](https://github.com/prdethxn/LedgerCore/actions/workflows/ci.yml/badge.svg)](https://github.com/prdethxn/LedgerCore/actions/workflows/ci.yml)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet)
![PostgreSQL 18](https://img.shields.io/badge/PostgreSQL-18-4169E1?logo=postgresql&logoColor=white)
![Testcontainers](https://img.shields.io/badge/Testcontainers-enabled-brightgreen)
![Hot-SKU Throughput](https://img.shields.io/badge/Hot--SKU_throughput-555_req%2Fs-blue)
![Index Speedup](https://img.shields.io/badge/Index_speedup-155x-blue)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)

A high-concurrency inventory and ledger API built using **.NET 10 Minimal APIs**, **Entity Framework Core**, and **PostgreSQL 18**. 

The API is designed to handle demanding inventory operations under heavy concurrent traffic. It prevents overselling during flash sales, avoids circular deadlocks during multi-warehouse transfers, ensures idempotency across parallel retries, and maintains an immutable audit ledger.

<img src="assets/demo.gif" alt="LedgerCore Demo" width="100%" />

## Reproducing Benchmarks

Clone the repository and run a single command to start PostgreSQL, execute the Testcontainers integration suite, and reproduce the headline k6 benchmarks.

## Interactive API UI

When running locally or via Docker Compose, open /scalar in your web browser to explore and test endpoints yourself with custom `Idempotency-Key` headers!

**Requirements:** Docker, .NET 10 SDK, and k6.

```bash
git clone https://github.com/prdethxn/LedgerCore.git
cd LedgerCore
./reproduce.sh
```

## Architecture
<img width="3100" height="2150" alt="Screenshot 2026-12-20 at 03 44 50" src="https://github.com/user-attachments/assets/751364b3-7418-44eb-8682-4afebbeea8e9" />

* **Transactional Idempotency:** Every write endpoint requires an `Idempotency-Key` header. The `Key`, `RequestHash`, `ResponseStatus`, and `ResponseBody` are stored in `idempotency_keys` and committed within the same transaction as the associated `movements`. When identical requests arrive simultaneously, PostgreSQL's `PRIMARY KEY` ensures only one request wins. The remaining requests catch the unique constraint violation (`23505`), roll back, and replay the stored response. Reusing the same key with a different request body (SHA-256 mismatch) returns `422`. Failed requests (`409`, `422`) are rolled back without leaving behind idempotency keys.
* **Deadlock Prevention:** Multi-location transfers lock rows in strict ascending `LocationId` order (`Math.Min` -> `Math.Max`). This prevents circular waits when opposing transfers occur simultaneously (`A -> B` and `B -> A`).
* **Append-Only Ledger:** A database-level `BEFORE UPDATE OR DELETE` trigger prevents any existing `movements` rows from being modified or deleted, keeping the ledger immutable.

## Data Model

<img width="1500" height="850" alt="Screenshot 2026-12-20 at 03 48 32" src="https://github.com/user-attachments/assets/73677f83-0960-41a9-a109-4c8a9685d972" />

## Locking Decision & Why

Both concurrency strategies are implemented behind `IStockConcurrencyStrategy` and can be selected through configuration using `ConcurrencyStrategy: Pessimistic` or `ConcurrencyStrategy: Optimistic`.

### Default Choice: Pessimistic Locking (`SELECT ... FOR UPDATE`)
Pessimistic locking is the default because inventory writes tend to concentrate around a small number of popular SKUs, particularly during flash sales and limited product drops. Holding a row-level mutex until the transaction commits ensures competing transactions are processed in an orderly queue with zero retries and a zero error rate.

### Why Not Optimistic Locking (`xmin` + Retry Jitter) by Default?
Optimistic concurrency performs just as well when traffic is distributed evenly across hundreds of SKUs. However, under heavy contention on a small number of SKUs, it can trigger retry storms: dozens of competing transactions repeatedly fail `SaveChangesAsync`, roll back, sleep, and re-read the database. In testing, this reduced throughput by ~40% and nearly doubled p95 tail latency.

## Benchmark Results & Methodology

### Method & Environment
* **Machine Specs:** Apple M1 Pro (10 cores), 16 GB RAM, macOS 27.2.1
* **Stack:** .NET 10.0.301 (Release), PostgreSQL 18.7 (Docker), k6 v2.4.0, Maximum Pool Size: 200
* **Single-Machine Caveat:** The .NET API, PostgreSQL container, and k6 load generator all ran on the same local machine, sharing its CPU and memory resources.
* **Protocol:** Each scenario included a 10-second warm-up followed by three measured runs (50 VUs, 20 seconds each). Tables were reset using `TRUNCATE` between runs. After every run, a SQL ledger reconciliation check verified that `SUM(Delta) = OnHand` and `SUM(ReservedDelta) = Reserved`. There were zero mismatches across all 18 runs.

### k6 Throughput & Latency (Median of 3 Runs)

| Scenario | Strategy | Throughput | p50 Latency | p95 Latency | p99 Max Latency | Error Rate |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Uniform Load** (500 SKUs, 50 VUs, 20s) | Pessimistic | 1,940.2 req/s | 22.15 ms | 33.03 ms | 84.42 ms | 0.00% |
| **Uniform Load** (500 SKUs, 50 VUs, 20s) | Optimistic | 1,835.5 req/s | 22.20 ms | 43.54 ms | 212.31 ms | 0.00% |
| **Hot-SKU Skewed Load** (3 SKUs, 50 VUs, 20s) | Pessimistic | 554.8 req/s | 23.38 ms | 418.62 ms | 2,358.05 ms | 0.00% |
| **Hot-SKU Skewed Load** (3 SKUs, 50 VUs, 20s) | Optimistic | 332.6 req/s | 33.13 ms | 784.51 ms | 1,698.07 ms | 1.44% |
| **Read-Heavy History** (90% Keyset Reads, 10% Writes, 50 VUs, 20s) | Pessimistic | 2,743.2 req/s | 1.08 ms | 16.05 ms | 2,821.75 ms | 0.00% |
| **Read-Heavy History** (90% Keyset Reads, 10% Writes, 50 VUs, 20s) | Optimistic | 1,701.0 req/s | 1.19 ms | 12.39 ms | 2,125.97 ms | 0.47% |

### Composite Index Query Plan (1,000,000 Rows)

Using `EXPLAIN (ANALYZE, BUFFERS)` with the following query:

```sql
WHERE "Sku" = 'SKU-4242'
ORDER BY "CreatedAt" ASC, "Id" ASC
LIMIT 51
```

| Configuration | Query Plan | 8 KB Buffers Touched | Execution Time |
| :--- | :--- | :--- | :--- |
| **Without Composite Index** | Parallel Seq Scan + Sort (quicksort, 999,900 rows filtered) | 10,402 (~81 MB) | 37.933 ms |
| **With `(Sku, CreatedAt, Id)` Index** | Index Scan (pre-ordered B-tree, zero sort) | 55 (~440 KB) | 0.244 ms **(155x faster)** |

## Verification Suite (`dotnet test`)

The integration suite covers the main concurrency and data integrity guarantees:

* **Oversell Test:** 500 concurrent tasks × 20 iterations (10,000 reserves) against 100 available units. Exactly 100 reservations succeed, 400 return `409 Conflict`, and there are zero oversells.
* **Idempotency Test:** 50 identical requests sent in parallel produce exactly one movement row and 50 identical responses. Reusing an existing key with a different request body correctly returns `422`.
* **Deadlock Transfer Test:** 200 concurrent opposing transfers (`Loc 1 <-> Loc 2`) complete with zero deadlocks and exact stock conservation.
* **Append-Only Ledger Test:** Direct SQL `UPDATE` and `DELETE` operations against `movements` correctly throw `PostgresException`.
* **Reconciliation Helper:** After every test, verifies that `SUM(Delta) = OnHand` and `SUM(ReservedDelta) = Reserved`.

## Gen AI Use

Gen AI was used to generate testing and benchmarking scripts, with human oversight. The README was also inputted into AI to help with formatting and grammar.

