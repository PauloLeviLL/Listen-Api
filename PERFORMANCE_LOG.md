# Listen API — Performance Log

Updated: 2026-12-12

## Instrumentation now available

- `Perf.Api`: HTTP method, route template, status, total server elapsed milliseconds, and current in-flight request count. Query strings, bodies, and identity values are not logged.
- `Perf.Db`: EF Core database command type and database execution duration; SQL text and parameters are not logged.
- `Perf.External`: external host, low-cardinality operation category, status or exception category, time to response headers, and concurrent external request count. Paths and query strings are omitted. YouTube operations use `youtube_track_search`, `youtube_video_search`, `youtube_playlist_search`, and `youtube_playlist_videos`. Batched YouTube search and playlist enumeration emit `Perf.YouTubeSearch` or `Perf.YouTubeBatchFetch` with item counts and partial/terminal state; incomplete candidate searches are not cached.
- `Perf.ProviderGate`: wait milliseconds, waiter count, and available permits for the existing media lookup (8), album resolution (6), and recommendation album seed (4) gates. All existing limits remain unchanged.
- `Perf.Cache`: provider memory-cache hit/miss by key category at Debug level (no search key).
- `Perf.Serialization`: SSE JSON conversion duration/bytes and general `IResult` response write duration/known content length.
- `Perf.Startup`: elapsed time through database migration and API readiness milestones.
- Performance events include a validated random correlation ID for requests that supply `X-Correlation-ID`; API, EF, external HTTP, provider gate/cache, and serialization logs carry the same ID where an ASP.NET activity is available. Query strings, bodies, identities, and tokens remain excluded.

Endpoint elapsed time includes awaited work and response writes; `Perf.Serialization` reports result-write time for endpoint results and isolates each SSE JSON conversion/size. `Perf.External` measures until headers arrive, not full body consumption. Cache events also cover trending and recommendations, without user identifiers.

## Confirmed findings and change

- `/api/catalog/search/overview` called `SearchOverviewAsync`, which searched tracks and albums, then called `SearchDetailedAsync` again for the same query with a different track limit. That repeated provider work on the overview fallback. The endpoint now shares one detailed candidate search with overview assembly; album search still overlaps the track search, ranking/persistence remain active, and artist cards use the ranked track results.
- `YouTubeProvider` gates are static/shared across searches and album resolution paths. They can create cross-feature contention by design. Runtime wait telemetry is in place so queue separation/priorities can be evaluated from observed wait distributions. No semaphore limit or queue topology was changed.
- `CatalogRepositoryService.GetCachedTracksAsync` currently loads up to 200 related records, then filters text in application memory. This is a code-confirmed inefficiency, but there are no query-plan or DB timing samples yet to justify a schema/query rewrite.
- `GetCachedTracksAsync` now filters each search term in PostgreSQL with escaped `ILIKE` predicates before ordering and limiting, rather than materializing 200 rows and filtering in memory. Existing trust/authenticity/popularity ordering is retained.
- The SSE search endpoint emits non-empty database results immediately, then emits the provider-enriched union with stable provider/external-ID deduplication. Candidate persistence uses its own DI scope and runs after the `done` event, so it does not gate progressive result delivery.
- Artist profiles supplement fewer than three resolved primary-provider albums with the existing YouTube album fallback, deduplicate across both sources, use a shorter cache TTL when no albums resolve, and request up to 50 album tracks (the provider lookup cap).
- The existing artist-profile GET remains supported. A new POST form accepts exact-name seed tracks from search and reuses them only after server validation of provider, artist, and YouTube ID; at least 18 valid tracks are required to skip the same-name provider search. Profile artwork, discography, popularity, library signals, and related artists retain their existing resolution paths.
- Availability no longer classifies arbitrary HTTP(S) URLs as `LICENSED STREAM`. YouTube Embed remains playable but offline-ineligible; other sources remain unavailable until an explicitly authorized offline provider integration exists. `/api/playback/resolve` still accepts its prior direct stream behavior for playback.

## Measurements available

Prior read-only production checks: `/health` returned HTTP 200; `/api/catalog/trending` returned HTTP 200, 383 bytes, one item. The sampled availability and playback-resolution calls for a YouTube Embed track returned HTTP 200 and correctly exposed no direct stream URL; the client-observed resolution round trip was 1,336 ms. This is a single-client point sample and cannot distinguish provider latency from API processing or network delay.

No representative production server logs, database access, or provider workload was available in this implementation turn. New structured metrics are ready, but actual API/DB/provider timing distributions, semaphore wait distributions, cache ratios, and concurrency peaks remain uncollected. Do not infer milliseconds or throughput from these code changes.

## Validation

- `dotnet build Listen.Api/Listen.Api.csproj --no-restore`: passed after the final instrumentation and overview deduplication changes. The build reported existing advisory NU1903 for `Microsoft.Bcl.Cryptography` 10.0.2.
- `dotnet build Listen.Api/Listen.Api.csproj -c Release --no-restore`: passed after this change with the existing NU1903 advisory. No API test project is present in this checkout.
- There is no API test project in this checkout. No database migration or production search endpoint was run for testing.

## Remaining measurements and risks

## Artist profile pending investigation (2026-12-12)

- Current source starts `/artist/{name}/albums` in `handleOpenArtist` before awaiting `getArtistProfile`; no profile-to-album dependency exists in that click path. Search also prefetches the first artist profile on the SSE artists event, so a DevTools profile request without an albums request can be a search prefetch rather than an opened artist page. Added `request_dispatched`, `prefetch_started`, and service network/cache/in-flight logs to distinguish them.
- The API profile has a primary YouTube detailed search plus Deezer album metadata, artist media, Deezer popularity, and related-artist work. Several optional stages shared an eight-slot media semaphore whose wait occurred before their internal provider timeout. Added operation-level deadlines covering queue wait and provider call: 15s for primary track search (failure returns an API error), 6s for optional profile enrichments, and 2s for personalized library DB lookup. Optional failures now log and fall back; request cancellation remains propagated. Album route has its own official-channel/metadata stage logs and existing album-gate wait/per-candidate metrics.
- Logs now include API endpoint/DB/provider durations, provider stage outcomes, single-flight joins/wait durations, response track and album counts, and frontend received/state/rendered counts. No token, user ID, or account data is logged.
- Real endpoint requests for Radiohead, The Beatles, and Queen could not be run from this workspace: DNS/network access to `listen-api-y1p6.onrender.com` failed (`Este host não é conhecido`) and local API startup lacks `Auth:JwtSecret`. The supplied DevTools evidence only includes response byte sizes and elapsed times, not payload track counts or internal server timings. Therefore the exact slow internal provider stage and the real API-to-render track count sequence remain unmeasured.
- The artist page regression is source-confirmed: the previous UI rendered a one-track search seed as the entire provisional profile after the full-profile skeleton had been removed. That was removed earlier; current loading state again uses the skeleton, and only complete profile payloads populate artist songs.

## Artist/home regression follow-up (2026-12-12)

- Added `Perf.ArtistProfile` logs for cache hits and completed profile responses, including top-track, single, album counts, and duration. Added `Perf.HomeAlbums` counts for cache hits and completed recommendation builds. Existing per-album provider failure logs remain in place.
- Empty album recommendation and artist discography responses now have a 30-second cache TTL; successful results retain the existing ten-minute/25-minute TTLs. This limits a transient provider miss from persisting across repeated user retries while avoiding an unbounded burst of repeated work.
- The catalog response path could not be exercised locally because required `Auth:JwtSecret` configuration is absent. The repository contains no API test project; three real authenticated artist endpoint comparisons and real home response measurements remain outstanding.
- Profile assembly no longer awaits up to 24 full album track resolutions behind `album_resolution`. It waits only for the existing short-capped Deezer album metadata lookup, then returns the top tracks and other non-album tracks; the separate discography route resolves album tracks independently. This removes album provider contention from the artist song response. Album metadata still filters album tracks from the singles list when available.

## Album loading follow-up (2026-12-12)

- Confirmed path: home `/api/recommendations` built up to 12 album seeds with nested YouTube playlist candidate resolution. It awaited every candidate before applying the result limit; all candidate resolutions shared the six-slot album gate with artist discography. One uncaught seed exception could fail the entire recommendation response. The desktop converted that failure into empty shelves/albums and cached recommendations, which looked like a load that never completed or an unexplained empty section.
- Artist profile awaited album discography before returning. The provider profile builder now delegates to the same cached/single-flight `GetArtistAlbumsAsync` operation exposed as `GET /api/catalog/artist/{name}/albums`, so the desktop can render album results separately while profile metadata resolves.
- Playlist candidates are now resolved in batches of the existing six-slot gate, stopping once the requested number of valid albums has been found. The concurrency limit was not raised. Per-candidate failures are logged and skipped; request cancellation still propagates and the gate is released in `finally`.
- Recommendation seed failures fall back to already available valid seed tracks. Empty album recommendation results use a shorter two-minute TTL (success remains ten minutes) to limit persistence of transient failures.
- Validation: Release build passed. Application startup was attempted but blocked before endpoint creation because local `Auth:JwtSecret` / `Auth__JwtSecret` is not configured (minimum 32 chars); therefore route initialization and live provider requests were not validated. No API test project is present in this checkout.
- No provider latency benchmarks were collected. The recorded 16-second semaphore wait remains evidence of contention, not a deadlock; real cold/warm timings and endpoint percentile changes require an authenticated production-like run.

## Remaining measurements and risks

- Run a representative workload and capture `Perf.Api`, `Perf.Db`, `Perf.External`, `Perf.ProviderGate`, `Perf.Cache`, and `Perf.Serialization` events. Compare route-specific percentiles and correlated timings before choosing priorities or altering limits.
- Current logs are emitted at Information for request, DB, external, gate, and serialization events; high request volume can create log volume. Cache hit/miss is Debug-level.
- External HTTP latency ends at response headers; provider body parsing/consumption is attributed to total endpoint/provider time, not the external TTFB metric.
- The overview deduplication and home-loading decoupling have not been measured against a real production-like workload yet.
- The desktop source calls some YouTube library clients directly; verify that those calls use the registered `YoutubeExplode` named handler. Custom library-owned HTTP clients may not pass through `Perf.External`.
