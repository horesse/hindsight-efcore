---
order: 20
sidebarTitle: Performance
---

# Performance

What Hindsight adds to a `SaveChanges`, measured with BenchmarkDotNet
(`benchmarks/Hindsight.Benchmarks`). One PostgreSQL 17 container serves the whole run; every case
uses its own database and measures one `SaveChanges` per iteration, re-seeding between iterations.
`None` is plain EF Core without Hindsight, the baseline.

Measured on an AMD Ryzen 7 7800X3D with Windows 11, .NET 11.0.0 (SDK 11.0.100), EF Core 11.0.1,
Npgsql EF Core provider 11.0.0, PostgreSQL 17 in Docker, and BenchmarkDotNet 0.16.0-preview.2.
Compare the writers using the baseline from the same run. To re-run the benchmarks, use:

```bash
dotnet run -c Release --project benchmarks/Hindsight.Benchmarks -- --filter '*'
```

## Updating a full batch

These Interceptor runs each measured 20 saves of 512 updates on PostgreSQL 17 with the same
benchmark harness. The first run of the new writer overlapped other checks. The isolated run
gives a better comparison. The allocation reduction was consistent across both runs.

| Interceptor writer | Mean | Median | Managed allocations |
|---|---:|---:|---:|
| Before (`377567c`) | 43.97 ms | 43.33 ms | 4.54 MB |
| Key-only updates, concurrent checks | 53.19 ms | 41.62 ms | 3.54 MB |
| Key-only updates, isolated | 34.50 ms | 32.40 ms | 3.56 MB |

Updates send only primary keys. PostgreSQL copies the saved values from the source table and
joins each updated row to its period boundary in the same statement.

## Insert, update, delete

The tables below predate the checks for reused keys and the update snapshot join. The mutation
suite also covers 511, 512, 513 and 1,000 rows to measure the cost of crossing a batch boundary.

Mean time of one `SaveChanges` over N temporal entities:

| operation | rows | None | Interceptor | Trigger |
|---|--:|--:|--:|--:|
| insert | 1 | 1.2 ms | 4.4 ms | 2.0 ms |
| insert | 100 | 10.9 ms | 15.7 ms | 16.5 ms |
| insert | 1,000 | 65.5 ms | 84.7 ms | 104.6 ms |
| update | 1 | 0.9 ms | 4.4 ms | 1.4 ms |
| update | 100 | 9.1 ms | 13.4 ms | 15.8 ms |
| delete | 1 | 0.9 ms | 4.6 ms | 1.3 ms |
| delete | 100 | 8.2 ms | 16.3 ms | 13.8 ms |

Managed allocations for the same calls:

| operation | rows | None | Interceptor | Trigger |
|---|--:|--:|--:|--:|
| insert | 1 | 13.48 KB | 20.51 KB | 15.02 KB |
| insert | 100 | 845 KB | 1,191 KB | 895 KB |
| insert | 1,000 | 8,425 KB | 11,938 KB | 8,918 KB |
| update | 1 | 8.46 KB | 16.65 KB | 9.85 KB |
| update | 100 | 534 KB | 905 KB | 567 KB |
| delete | 1 | 7.65 KB | 17.37 KB | 9.18 KB |
| delete | 100 | 384 KB | 830 KB | 433 KB |

- **Trigger** takes about 1.5–1.8× the baseline for the 100- and 1,000-row cases. PostgreSQL writes
  history inside the same statement. The change-context benchmark below measures the extra round
  trip when a provider is configured.
- **Interceptor** takes about 1.4–2× the baseline for the 100-row cases. Each SQL statement writes
  a group of rows of the same type and operation. A single row uses a cached SQL template with one
  command for each database operation. Deletes read and lock the source rows before saving.
- Single-row timings are sensitive to round-trip latency.

## Change context

The same 100-row update, with and without an `IChangeContextProvider` (a fixed provider with no I/O,
so this is the plumbing only):

| writer | without | with | change in allocations |
|---|--:|--:|--:|
| Interceptor | 21.31 ms | 18.04 ms | under 1 KB |
| Trigger | 18.98 ms | 19.61 ms | +24.46 KB |

The timing confidence intervals overlap for each writer. Trigger adds a `set_config` round trip per
`SaveChanges`. Interceptor sends the five context columns in its existing history batch.

## Tracked but unchanged entities

A context that tracks many entities but changes one of them still pays for change detection over the
whole graph. `ChangeTrackerOverheadBenchmarks` measures one `SaveChanges` that changes one `Policy`
while `TrackedUnchangedCount` other policies sit unchanged in the same context. Wall-clock time at this
scale is mostly noise, so allocations are the signal:

| TrackedUnchangedCount | None | Interceptor | Trigger |
|--:|--:|--:|--:|
| 0 | 8.46 KB | 16.65 KB | 9.85 KB |
| 100 | 54.50 KB | 115.34 KB | 105.42 KB |
| 1,000 | 469.34 KB | 1,001.20 KB | 963.16 KB |
| 10,000 | 4,617.78 KB | 9,860.66 KB | 9,541.36 KB |

The remaining overhead, about 2× at 10,000 tracked entities, is one extra change-detection pass that
Hindsight runs before the writer, so it can reject a save of a historical snapshot before anything is
written. To re-run only this benchmark:

```bash
dotnet run -c Release --project benchmarks/Hindsight.Benchmarks -- --filter '*ChangeTrackerOverheadBenchmarks*'
```
