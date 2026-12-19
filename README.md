# LedgerCore

A high-concurrency inventory and ledger API built using .NET 10 Minimal
APIs, Entity Framework Core, and PostgreSQL 18.

The API is designed to handle demanding inventory operations,
particularly under heavy concurrent traffic. It prevents overselling
during flash sales, avoids circular deadlocks during multi-warehouse
transfers, ensures idempotency across parallel retries, and maintains an
immutable audit ledger.

## Reproducing Benchmarks

Clone the repository and run a single command to start PostgreSQL,
execute the Testcontainers integration suite, and reproduce the headline
k6 benchmarks.

**Requirements:** Docker, .NET 10 SDK, and k6.

``` bash
git clone https://github.com/<YOUR_GITHUB_USERNAME>/LedgerCore.git
cd LedgerCore
./reproduce.sh
```

## Architecture

[INSERT DIAGRAM]

-   **Transactional Idempotency:** Every write endpoint requires an
    `Idempotency-Key` header. The
    `(Key, RequestHash, ResponseStatus, ResponseBody)` is stored in
    `idempotency_keys` and committed within the same transaction as the
    associated movements. When identical requests arrive simultaneously,
    PostgreSQL's PRIMARY KEY ensures only one request wins. The
    remaining requests catch the unique constraint violation (`23505`),
    roll back, and replay the stored response. Reusing the same key with
    a different request body (SHA-256 mismatch) returns `422`. Failed
    requests (`409`/`422`) are rolled back without leaving behind
    idempotency keys.

-   **Deadlock Prevention:** Multi-location transfers lock rows in
    strict ascending `LocationId` order (`Math.Min` → `Math.Max`). This
    prevents circular waits when opposing transfers occur simultaneously
    (A → B and B → A).

-   **Append-Only Ledger:** A database-level `BEFORE UPDATE OR DELETE`
    trigger prevents any existing `movements` rows from being modified
    or deleted, keeping the ledger immutable.

## Data Model

[INSERT DIAGRAM]

## Locking Decision & Why

Both concurrency strategies are implemented behind
`IStockConcurrencyStrategy` and can be selected through configuration
using `ConcurrencyStrategy = "Pessimistic"` or
`ConcurrencyStrategy = "Optimistic"`.

-   **Default Choice --- Pessimistic Locking
    (`SELECT *, xmin ... FOR UPDATE`):** Pessimistic locking is the
    default because inventory writes tend to concentrate around a small
    number of popular SKUs, particularly during flash sales and limited
    product drops. Holding a row-level mutex until the transaction
    commits ensures competing transactions are processed in an orderly
    queue, with zero retries and zero error rate.

-   **Why Not Optimistic Locking (`xmin` + Retry Jitter) by Default:**
    Optimistic concurrency performs just as well when traffic is
    distributed evenly across hundreds of SKUs. However, under heavy
    contention on a small number of SKUs, it can trigger retry storms.
    Dozens of competing transactions repeatedly fail
    `SaveChangesAsync()`, roll back, sleep, and re-read the database. In
    testing, this reduced throughput by 40% and nearly doubled p95 tail
    latency.

## Benchmark Results & Methodology

### Method & Environment

-   **Machine Specs:** Apple M1 Pro (10 cores), 16 GB RAM, macOS 27.2.1,
    .NET 10.0.301 (Release), PostgreSQL 18.7 (Docker), k6 v2.4.0
    (Maximum Pool Size=200).
-   **Single-Machine Caveat:** The .NET API, PostgreSQL container, and
    k6 load generator all ran on the same local machine, sharing its CPU
    and memory resources.
-   **Protocol:** Each scenario included a 10-second warm-up, followed
    by three measured runs (50 VUs, 20 seconds each). Tables were reset
    using `TRUNCATE` between runs. After every run, a SQL ledger
    reconciliation check verified that `SUM(Delta) == OnHand` and
    `SUM(ReservedDelta) == Reserved`. There were zero mismatches across
    all 18 runs.

### k6 Throughput & Latency (Median of 3 Runs)

  -----------------------------------------------------------------------------------
  Scenario     Strategy        Throughput        p50        p95  p99 / Max Error Rate
                                             Latency    Latency            
  ------------ ------------- ------------ ---------- ---------- ---------- ----------
  Uniform Load Pessimistic        1,940.2   22.15 ms   33.03 ms   84.42 ms      0.00%
  (500 SKUs,                        req/s                                  
  50 VUs, 20s)                                                             

  Uniform Load Optimistic         1,835.5   22.20 ms   43.54 ms  212.31 ms      0.00%
  (500 SKUs,                        req/s                                  
  50 VUs, 20s)                                                             

  Hot-SKU      Pessimistic    554.8 req/s   23.38 ms  418.62 ms   2,358.05      0.00%
  Skewed Load                                                           ms 
  (3 SKUs, 50                                                              
  VUs, 20s)                                                                

  Hot-SKU      Optimistic     332.6 req/s   33.13 ms  784.51 ms   1,698.07      1.44%
  Skewed Load                                                           ms 
  (3 SKUs, 50                                                              
  VUs, 20s)                                                                

  Read-Heavy   Pessimistic        2,743.2    1.08 ms   16.05 ms   2,821.75      0.00%
  History (90%                      req/s                               ms 
  Keyset Reads                                                             
  / 10%                                                                    
  Writes, 50                                                               
  VUs, 20s)                                                                

  Read-Heavy   Optimistic         1,701.0    1.19 ms   12.39 ms   2,125.97      0.47%
  History (90%                      req/s                               ms 
  Keyset Reads                                                             
  / 10%                                                                    
  Writes, 50                                                               
  VUs, 20s)                                                                
  -----------------------------------------------------------------------------------

### Composite Index Query Plan (1,000,000 Rows)

Using `EXPLAIN (ANALYZE, BUFFERS)` with the following query:

``` sql
WHERE "Sku" = 'SKU-4242'
ORDER BY "CreatedAt" ASC, "Id" ASC
LIMIT 51;
```

  ----------------------------------------------------------------------------------------
  Configuration                  Query Plan      8 KB Buffers Touched       Execution Time
  ------------------------------ --------------- -------------------- --------------------
  Without Composite Index        Parallel Seq        10,402 (\~81 MB)            37.933 ms
                                 Scan + Sort                          
                                 (quicksort)                          
                                 (999,900 rows                        
                                 filtered)                            

  With                           Index Scan             55 (\~440 KB)       0.244 ms (155×
  `("Sku", "CreatedAt", "Id")`   (pre-ordered                                      faster)
                                 B-tree, zero                         
                                 sort)                                
  ----------------------------------------------------------------------------------------

### Verification Suite (`dotnet test`)

The integration suite covers the main concurrency and data integrity
guarantees:

-   **Oversell Test:** 500 concurrent tasks × 20 iterations (10,000
    reserves) against 100 available units. Exactly 100 reservations
    succeed, 400 return `409 Conflict`, and there are zero oversells.

-   **Idempotency Test:** 50 identical requests sent in parallel produce
    exactly one movement row and 50 identical responses. Reusing an
    existing key with a different request body correctly returns `422`.

-   **Deadlock Transfer Test:** 200 concurrent opposing transfers (Loc 1
    ↔ Loc 2) complete with zero deadlocks and exact stock conservation.

-   **Append-Only Ledger Test:** Direct SQL `UPDATE` and `DELETE`
    operations against `movements` correctly throw `PostgresException`.

-   **Reconciliation Helper:** After every test, verifies that
    `SUM(Delta) == OnHand` and `SUM(ReservedDelta) == Reserved`.


## Gen AI Use
Gen AI was used to generate testing and benchmarking scripts, with human oversight. The README was also inputted into AI to help with formatting and grammar.

