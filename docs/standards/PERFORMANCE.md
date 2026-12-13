# Performance standard

Performance is a primary requirement. Measure before and after any change to the scan engine, monitoring or large grids,
with `tools/IPMaster.Bench` (synthetic probes, no network traffic). Baseline and method:
[docs/audit/PERFORMANCE-BASELINE.md](../audit/PERFORMANCE-BASELINE.md).

| ID | Requirement | Pri. | Acceptance | Verification |
|---|---|---|---|---|
| IPM-PERF-001 | Scheduler efficiency at 100,000 addresses ≥ 90 % of the theoretical floor (silent hosts × timeout ÷ concurrency) with 256 probes, 200 ms timeout | P1 | baseline 94.4–94.9 % | Bench (manual run; record in the audit) |
| IPM-PERF-002 | Throughput regression > 5 % at 10,000 or 100,000 addresses blocks a change unless explained | P1 | run-to-run variability measured at ≤ 1.5 % | Bench |
| IPM-PERF-003 | Bounded work only: bounded channels and semaphores, no task per address, cooperative cancellation | P1 | peak workers ≤ the limit (bench prints it) | Bench + Review |
| IPM-PERF-004 | Stop is fast: a running 10,000-address scan stops within 50 ms of cancellation | P1 | baseline 2 ms; 100,000: 15 ms | Bench |
| IPM-PERF-005 | Memory stays bounded: peak working set at 100,000 addresses ≤ 200 MB in the bench | P1 | baseline 119 MB | Bench |
| IPM-PERF-006 | The UI thread does no per-device work; the results grid stays responsive at 65,536 rows | P1 | grid test | Auto |
| IPM-PERF-007 | Benchmarks are never improved by reducing coverage, accuracy or probes | P1 | review | Review |
| IPM-PERF-008 | Every benchmark result records hardware, OS, runtime, configuration and the number of runs | P1 | audit format | Review |
