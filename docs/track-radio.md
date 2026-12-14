# Track Radio rollout

Track Radio is enabled by default in the Desktop build and in the API's checked-in
`ListenBrainz:TrackRadioEnabled` setting. The API accepts the standard ASP.NET
environment override `ListenBrainz__TrackRadioEnabled`; set it to `true` to
enable ListenBrainz or `false` to disable it. For the Vite/Tauri build, set
`VITE_TRACK_RADIO_ENABLED=false` only when explicitly disabling the feature.
Render's effective environment cannot be read from this repository; check its
service environment for an override before a rollout. No credentials or API
tokens are needed for the public ListenBrainz endpoint.

The Track Radio endpoint first looks up the selected provider ID in
`CatalogTrackSources` and reads that track's `CatalogArtist.MusicBrainzArtistMbid`.
The nullable column migration is applied by the API at startup. Catalog ingestion
currently creates and updates artists from display names, channels, and artwork;
it does not populate MusicBrainz MBIDs. Therefore, ListenBrainz is eligible only
for catalog artists whose MBID has been curated into that field. Other seeds keep
working through the legacy discovery fallback.

Do not assign an MBID from a fuzzy artist-name match. Curate one only after
confirming the MusicBrainz artist identity against trusted artist/catalog
metadata, then store its canonical UUID in `CatalogArtists.MusicBrainzArtistMbid`.
If multiple MusicBrainz artists fit the available evidence, leave the field null;
the request safely uses legacy discovery instead. A live catalog count requires
read access to the deployed database and is not available from this source tree.

The endpoint resolves playback candidates through the existing official YouTube
search and strict title/artist/duration checks. ListenBrainz contributes discovery
metadata only; it does not provide audio. The response's `HasMore` flag describes
additional candidates in that request's in-memory discovery result, not upstream
pagination. The Desktop stops refill attempts when a response adds no new eligible
candidates.
