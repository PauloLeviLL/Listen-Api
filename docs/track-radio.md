# Track Radio

Track Radio discovers recordings through ListenBrainz LB Radio and resolves them to official YouTube results. MusicBrainz recording MBIDs and artist credits establish candidate identity; strict artist/title matching and duration checks remain required when a MusicBrainz duration exists. ListenBrainz supplies discovery metadata only, not audio.

## Seed identity

`/api/recommendations/track` first looks up the exact provider ID in `CatalogTrackSources`. A catalog match supplies the seed title, artist, and duration without fetching the video from YouTube. A curated `CatalogArtist.MusicBrainzArtistMbid` can establish the seed artist directly; otherwise the API uses exact MusicBrainz recording and artist-credit checks. It does not infer an MBID from a fuzzy artist-name match.

For a YouTube seed that is not linked to the catalog, the API resolves metadata by the exact YouTube video ID. Valid metadata is cached in memory for six hours and same-ID requests share one in-flight resolution. Invalid IDs and videos that YouTube reports as unavailable return 404. Temporary provider failures are not cached as missing videos and return 503.

## YouTube rate limits

The API observes `Retry-After` from YouTube 429 responses. When a usable value is present, a process-wide circuit prevents further `YoutubeExplode` HTTP calls until that time. The API returns 503 for a seed lookup blocked by this circuit and includes `Retry-After` when known. If YouTube supplies no reliable retry time, the API does not invent one. Track Radio stops the current candidate search sequence, preserves already validated candidates, and the Desktop suppresses automatic discovery retries for the session. A user can retry explicitly.

Candidate searches use single-flight and a result cache by normalized query. Successful candidate lists are cached for 20 minutes; empty results for two minutes. Failures are not cached as empty musical matches. A 429 or another temporary search failure stops remaining searches in that discovery attempt. Already validated recommendations may still be returned with `temporarilyUnavailable=true`; when none are available, the API returns 503.

## Discovery sessions and batches

The Desktop creates a UUID for each playback session and sends it as `sessionId`. API discovery state is scoped by authenticated user, playback session, and seed artist MBID. A source pool is fetched once for that scope and retained in process memory for a sliding two-hour lifetime. Each request processes at most `ListenBrainz:MaxTrackRadioCandidatesToResolve` not-yet-processed recordings. Recording MBIDs and canonical artist/title search identities are tracked across batches, and validated candidates remain available for subsequent requests. Desktop exclusions are applied when selecting each response.

The application cursor is an offset into the candidate set already returned by LB Radio. It is not an upstream ListenBrainz cursor or a claim that more ListenBrainz data exists. The client may process candidates in later batches from that same response. If the session expires or the API process restarts, the in-memory cursor is lost; the next request creates a fresh bounded discovery session and may reprocess candidates, while Desktop track-key exclusions prevent already delivered tracks from re-entering its queue.

To limit musical drift, the first seed artist in a session establishes a neighborhood from LB Radio's valid similar-artist MBIDs. New seed artists are accepted only when they belong to that original neighborhood. Results from their own LB Radio pools are retained only when the candidate artist is also in the original neighborhood. Every result still passes the same recording-credit and YouTube identity checks. After a process restart, the currently playing seed becomes the root of a new in-memory neighborhood.

## Response semantics

- `hasMore` means additional already-resolved, eligible candidates remain in the current in-memory result beyond this response's limit.
- `hasCandidatesToProcess` means unprocessed entries remain in the already-received LB Radio pool. They may still be rejected by identity or playback validation; this flag does not promise another recommendation.
- `temporarilyUnavailable` distinguishes a provider interruption from a completed discovery with no usable candidates.
- A completed empty pool means the current bounded session has no more candidates to resolve. It does not mean LB Radio has a global pagination cursor or that all possible recommendations have been exhausted.

The LB Radio response is cached for 30 minutes by seed artist and query parameters. Its API endpoint has no documented pagination cursor; Track Radio does not synthesize one.

## Configuration and operations

The API's `ListenBrainz:TrackRadioEnabled` setting defaults to enabled in the checked-in configuration. The public ListenBrainz endpoint requires no token. The effective hosted configuration must be checked in the hosting environment.

The API logs correlation IDs, the discovery session ID, seed MBID, raw and processed pool counts, cache/provider outcomes, candidate rejection counts, rate-limit interruption, and final queue candidates. It does not log credentials or tokens.

Automated tests use fakes and do not validate real ListenBrainz, MusicBrainz, or YouTube availability. A real integration check must exercise the authenticated API and Desktop playback flow separately.
