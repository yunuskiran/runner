# Runner single-round-trip commands and busy polling

Run on 2026-12-14 against SQL Server 2022 (local container): 200 jobs per run, 10 ms body, 2 worker processes with 8 slots each, 20 warm-up jobs, 35 s settling and 30 s idle measurement, `responsive` profile, 3 repetitions in interleaved order. No other workload ran during the measurement.

Runner settings (explicit): `PollMilliseconds` 1000, `BusyPollMilliseconds` 50, idle poll cap 1 s, job heartbeat 15 s, node heartbeat 10 s, scheduler 5 s. Hangfire uses the profile settings recorded in the raw report.

Median and min–max across local samples; ranges are not confidence intervals. Shared development hardware, not production capacity or a universal ranking. Completed SQL requests are RPC + batches including connection resets; they do not measure all database resources.

| Engine | Samples | Jobs/s median (range) | P95 business ms median | Load SQL requests/job | Idle completed SQL requests/s | Worker CPU ms (load) |
| --- | --- | --- | --- | --- | --- | --- |
| runner | 3 | 185.72 (160.95–198.19) | 716.7 | 7.21 | 5.392 | 660 |
| hangfire | 3 | 147.81 (134.93–148.30) | 713.3 | 28.16 | 5.458 | 1530 |

Reference before these changes (same machine and profile, measured earlier the same day): Runner 83.3 jobs/s and 15.24 SQL requests/job versus Hangfire 129.1 jobs/s and 28.18 SQL requests/job.

What changed:

- Package-free claims, renewals, completions and unkeyed enqueues on PostgreSQL/SQL Server run as one fenced batch or CTE (`PlainJobCommands`), keeping the lease-token/attempt/state/expiry predicates and committing the journal in the same transaction.
- Node heartbeat batches the cluster-clock sample, heartbeat update, drain read and package marker into one round trip.
- After a dispatch cycle finds work, the next polls start at `BusyPollMilliseconds` and double back to `PollMilliseconds`; idle jitter is ±10% around the delay.

Raw input: `docs/benchmarks/raw/optimization-2026-12-14.json`.
