# Listen API — Performance Log

Updated: 2026-12-11

## Instrumentation now available

- `Perf.Api`: HTTP method, route template, status, total server elapsed milliseconds, and current in-flight request count. Query strings, bodies, and identity values are not logged.
- `Perf.Db`: EF Core database command type and database execution duration; SQL text and parameters are not logged.
- `Perf.External`: external host, status or exception category, time to response headers, and concurrent external request count. Paths and query strings are omitted.
- `Perf.ProviderGate`: wait milliseconds, waiter count, and available permits for the existing media lookup (8), album resolution (6), and recommendation album seed (4) gates. All existing limits remain unchanged.
- `Perf.Cache`: provider memory-cache hit/miss by key category at Debug level (no search key).
- `Perf.Serialization`: SSE JSON conversion duration/bytes and general `IResult` response write duration/known content length.
- `Perf.Startup`: elapsed time through database migration and API readiness milestones.

Endpoint elapsed time includes awaited work and response writes; `Perf.Serialization` reports result-write time for endpoint results and isolates each SSE JSON conversion/size. `Perf.External` measures until headers arrive, not full body consumption. Cache events also cover trending and recommendations, without user identifiers.

## Confirmed findings and change

- `/api/catalog/search/overview` called `SearchOverviewAsync`, which searched tracks and albums, then called `SearchDetailedAsync` again for the same query with a different track limit. That repeated provider work on the overview fallback. The endpoint now shares one detailed candidate search with overview assembly; album search still overlaps the track search, ranking/persistence remain active, and artist cards use the ranked track results.
- `YouTubeProvider` gates are static/shared across searches and album resolution paths. They can create cross-feature contention by design. Runtime wait telemetry is in place so queue separation/priorities can be evaluated from observed wait distributions. No semaphore limit or queue topology was changed.
- `CatalogRepositoryService.GetCachedTracksAsync` currently loads up to 200 related records, then filters text in application memory. This is a code-confirmed inefficiency, but there are no query-plan or DB timing samples yet to justify a schema/query rewrite.

## Measurements available

Prior read-only production checks: `/health` returned HTTP 200; `/api/catalog/trending` returned HTTP 200, 383 bytes, one item. The sampled availability and playback-resolution calls for a YouTube Embed track returned HTTP 200 and correctly exposed no direct stream URL; the client-observed resolution round trip was 1,336 ms. This is a single-client point sample and cannot distinguish provider latency from API processing or network delay.

No representative production server logs, database access, or provider workload was available in this implementation turn. New structured metrics are ready, but actual API/DB/provider timing distributions, semaphore wait distributions, cache ratios, and concurrency peaks remain uncollected. Do not infer milliseconds or throughput from these code changes.

## Validation

- `dotnet build Listen.Api/Listen.Api.csproj --no-restore`: passed after the final instrumentation and overview deduplication changes. The build reported existing advisory NU1903 for `Microsoft.Bcl.Cryptography` 10.0.2.
- There is no API test project in this checkout. No database migration or production search endpoint was run for testing.

## Remaining measurements and risks

- Run a representative workload and capture `Perf.Api`, `Perf.Db`, `Perf.External`, `Perf.ProviderGate`, `Perf.Cache`, and `Perf.Serialization` events. Compare route-specific percentiles and correlated timings before choosing priorities or altering limits.
- Current logs are emitted at Information for request, DB, external, gate, and serialization events; high request volume can create log volume. Cache hit/miss is Debug-level.
- External HTTP latency ends at response headers; provider body parsing/consumption is attributed to total endpoint/provider time, not the external TTFB metric.
- The overview deduplication and home-loading decoupling have not been measured against a real production-like workload yet.
- The desktop source calls some YouTube library clients directly; verify that those calls use the registered `YoutubeExplode` named handler. Custom library-owned HTTP clients may not pass through `Perf.External`.
