using Listen.Api.Domain;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class CanonicalTrackKeyCompatibilityTests
{
    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
            .Options);

    [Fact]
    public void BuildCanonicalTrackKey_KeepsLatinStableAndSeparatesLegacyUnicodeKeys()
    {
        Assert.Equal("beyonce::halo", YouTubeProvider.BuildLegacyCanonicalTrackKey("Beyoncé", "Halo"));
        Assert.Equal("beyonce::halo", YouTubeProvider.BuildCanonicalTrackKey("Beyoncé", "Halo"));

        Assert.Equal("::", YouTubeProvider.BuildLegacyCanonicalTrackKey("Кино", "Песня"));
        Assert.Equal("кино::песня", YouTubeProvider.BuildCanonicalTrackKey("Кино", "Песня"));

        Assert.Equal(
            YouTubeProvider.BuildLegacyCanonicalTrackKey("Кино", "Песня"),
            YouTubeProvider.BuildLegacyCanonicalTrackKey("Мумий Тролль", "Владивосток"));
        Assert.NotEqual(
            YouTubeProvider.BuildCanonicalTrackKey("Кино", "Песня"),
            YouTubeProvider.BuildCanonicalTrackKey("Мумий Тролль", "Владивосток"));

        Assert.Equal("beyonce::", YouTubeProvider.BuildLegacyCanonicalTrackKey("Beyoncé", "Песня"));
        Assert.Equal("beyonce::песня", YouTubeProvider.BuildCanonicalTrackKey("Beyoncé", "Песня"));
        Assert.Equal("::halo", YouTubeProvider.BuildLegacyCanonicalTrackKey("Кино", "Halo"));
        Assert.Equal("кино::halo", YouTubeProvider.BuildCanonicalTrackKey("Кино", "Halo"));
        Assert.Equal("кино beyonce::halo", YouTubeProvider.BuildCanonicalTrackKey("Кино & Beyoncé", "Halo"));
    }

    [Theory]
    [InlineData("Кино", "Песня", "::", "кино::песня")]
    [InlineData("周杰倫", "晴天", "::", "周杰倫::晴天")]
    [InlineData("أحمد", "نور", "::", "احمد::نور")]
    [InlineData("Кино", "Halo", "::halo", "кино::halo")]
    public async Task CatalogLookup_PlayableMatch_ResolvesRowsStoredWithLegacyCanonicalKey(
        string artistName,
        string title,
        string expectedLegacyKey,
        string expectedCurrentKey)
    {
        await using var db = NewDb();
        var legacyKey = YouTubeProvider.BuildLegacyCanonicalTrackKey(artistName, title);
        Assert.Equal(expectedLegacyKey, legacyKey);
        Assert.Equal(expectedCurrentKey, YouTubeProvider.BuildCanonicalTrackKey(artistName, title));

        var artist = new CatalogArtist
        {
            Name = artistName,
            NormalizedName = artistName.ToLowerInvariant(),
            SearchNormalizedName = ArtistNameNormalizer.NormalizeKey(artistName)
        };
        var track = new CatalogTrackItem
        {
            Artist = artist,
            Title = title,
            CanonicalKey = legacyKey,
            DurationSeconds = 200
        };
        const string providerId = "legacyVid01";
        var source = new CatalogTrackSource
        {
            Track = track,
            Provider = "youtube",
            ProviderTrackId = providerId,
            ChannelId = "channel-legacy",
            ChannelTitle = artistName,
            TrustLevel = OfficialTrustLevel.HighConfidence
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.Add(track);
        db.CatalogTrackSources.Add(source);
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);
        var resolved = await lookup.FindPlayableMatchAsync(artistName, title, null, "https://api");

        Assert.NotNull(resolved);
        Assert.Equal(providerId, resolved.ExternalId);
        Assert.Equal(artistName, resolved.Artist);
        Assert.Equal(title, resolved.Title);
        Assert.Equal("https://api/api/catalog/stream/" + providerId, resolved.StreamUrl);
        var storedArtist = await db.CatalogArtists.AsNoTracking().SingleAsync();
        Assert.Equal(artistName.ToLowerInvariant(), storedArtist.NormalizedName);
        Assert.Equal(ArtistNameNormalizer.NormalizeKey(artistName), storedArtist.SearchNormalizedName);
    }

    [Fact]
    public async Task CatalogLookup_PlayableMatch_RejectsLegacyCollisionOwnedByDifferentTrack()
    {
        await using var db = NewDb();
        var storedArtist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var storedTrack = new CatalogTrackItem
        {
            Artist = storedArtist,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        var source = new CatalogTrackSource
        {
            Track = storedTrack,
            Provider = "youtube",
            ProviderTrackId = "kinoVid0001",
            ChannelId = "ch-kino",
            ChannelTitle = "Кино",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial
        };
        db.CatalogArtists.Add(storedArtist);
        db.CatalogTrackItems.Add(storedTrack);
        db.CatalogTrackSources.Add(source);
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);

        Assert.Null(await lookup.FindPlayableMatchAsync("Мумий Тролль", "Владивосток", null, "https://api"));
        Assert.Null(await lookup.FindPlayableMatchAsync("周杰倫", "Песня", null, "https://api"));

        var original = await lookup.FindPlayableMatchAsync("Кино", "Песня", null, "https://api");
        Assert.NotNull(original);
        Assert.Equal("kinoVid0001", original.ExternalId);
    }

    [Fact]
    public async Task CatalogLookup_PlayableMatch_PrefersCurrentKeyRepresentationWhenBothExist()
    {
        await using var db = NewDb();
        var artist = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        var currentTrack = new CatalogTrackItem
        {
            Artist = artist,
            Title = "Песня",
            CanonicalKey = "кино::песня",
            DurationSeconds = 200
        };
        var legacySource = new CatalogTrackSource
        {
            Track = legacyTrack,
            Provider = "youtube",
            ProviderTrackId = "legacyVid01",
            ChannelId = "ch-legacy",
            ChannelTitle = "Кино",
            TrustLevel = OfficialTrustLevel.ConfirmedOfficial
        };
        var currentSource = new CatalogTrackSource
        {
            Track = currentTrack,
            Provider = "youtube",
            ProviderTrackId = "currentVid1",
            ChannelId = "ch-current",
            ChannelTitle = "Кино",
            TrustLevel = OfficialTrustLevel.HighConfidence
        };
        db.CatalogArtists.Add(artist);
        db.CatalogTrackItems.AddRange(legacyTrack, currentTrack);
        db.CatalogTrackSources.AddRange(legacySource, currentSource);
        await db.SaveChangesAsync();

        var lookup = new EfTrackRadioCatalogLookup(db);
        var resolved = await lookup.FindPlayableMatchAsync("Кино", "Песня", null, "https://api");

        Assert.NotNull(resolved);
        Assert.Equal("currentVid1", resolved.ExternalId);
        Assert.Equal(
            currentTrack.Id,
            (await db.CatalogTrackSources.AsNoTracking()
                .SingleAsync(item => item.ProviderTrackId == "currentVid1")).TrackId);
    }

    [Fact]
    public async Task CatalogLookup_FallbackCandidates_ExcludeSeedAndDeduplicateLegacyAndCurrentRepresentations()
    {
        await using var db = NewDb();
        var kino = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var ocean = new CatalogArtist
        {
            Name = "Океан Ельзи",
            NormalizedName = "океан ельзи",
            SearchNormalizedName = "океан ельзи"
        };
        var legacySeedTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        var currentSeedTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "кино::песня",
            DurationSeconds = 200
        };
        var otherKinoTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Другой",
            CanonicalKey = "кино::другой",
            DurationSeconds = 190
        };
        var oceanTrack = new CatalogTrackItem
        {
            Artist = ocean,
            Title = "Обійми",
            CanonicalKey = "океан ельзи::обійми",
            DurationSeconds = 210
        };
        db.CatalogArtists.AddRange(kino, ocean);
        db.CatalogTrackItems.AddRange(legacySeedTrack, currentSeedTrack, otherKinoTrack, oceanTrack);
        db.CatalogTrackSources.AddRange(
            Source(legacySeedTrack, "legacySd001", "Кино", 100),
            Source(currentSeedTrack, "curSeed0001", "Кино", 90),
            Source(otherKinoTrack, "otherKin001", "Кино", 80),
            Source(oceanTrack, "oceanSrc001", "Океан Ельзи", 70));
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid001",
            "Песня",
            "Кино",
            "Album",
            200,
            string.Empty,
            "https://api/api/catalog/stream/seedVid001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            Guid.Empty,
            seed,
            "Кино",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            10,
            "https://api");

        Assert.Equal(2, candidates.Count);
        Assert.Equal(
            new[] { "otherKin001", "oceanSrc001" }.OrderBy(id => id, StringComparer.Ordinal),
            candidates.Select(candidate => candidate.Track.ExternalId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.DoesNotContain(candidates,
            candidate => candidate.Track.ExternalId is "legacySd001" or "curSeed0001");
    }

    [Fact]
    public async Task CatalogLookup_FallbackCandidates_DeduplicateLegacyAndCurrentRowsWithSameIdentity()
    {
        await using var db = NewDb();
        var kino = new CatalogArtist
        {
            Name = "Кино",
            NormalizedName = "кино",
            SearchNormalizedName = "кино"
        };
        var ocean = new CatalogArtist
        {
            Name = "Океан Ельзи",
            NormalizedName = "океан ельзи",
            SearchNormalizedName = "океан ельзи"
        };
        var legacyTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "::",
            DurationSeconds = 200
        };
        var currentTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Песня",
            CanonicalKey = "кино::песня",
            DurationSeconds = 200
        };
        var seedTrack = new CatalogTrackItem
        {
            Artist = kino,
            Title = "Другой",
            CanonicalKey = "кино::другой",
            DurationSeconds = 190
        };
        var oceanTrack = new CatalogTrackItem
        {
            Artist = ocean,
            Title = "Обійми",
            CanonicalKey = "океан ельзи::обійми",
            DurationSeconds = 210
        };
        db.CatalogArtists.AddRange(kino, ocean);
        db.CatalogTrackItems.AddRange(legacyTrack, currentTrack, seedTrack, oceanTrack);
        db.CatalogTrackSources.AddRange(
            Source(legacyTrack, "legacySd001", "Кино", 100),
            Source(currentTrack, "curSeed0001", "Кино", 90),
            Source(seedTrack, "seedOther01", "Кино", 95),
            Source(oceanTrack, "oceanSrc001", "Океан Ельзи", 70));
        await db.SaveChangesAsync();

        var seed = new YouTubeCatalogTrack(
            "youtube",
            "seedVid0001",
            "Другой",
            "Кино",
            "Album",
            190,
            string.Empty,
            "https://api/api/catalog/stream/seedVid0001");
        var lookup = new EfTrackRadioCatalogLookup(db);

        var candidates = await lookup.FindFallbackCandidatesAsync(
            Guid.Empty,
            seed,
            "Кино",
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            10,
            "https://api");

        Assert.Equal(2, candidates.Count);
        Assert.Equal(
            new[] { "legacySd001", "oceanSrc001" }.OrderBy(id => id, StringComparer.Ordinal),
            candidates.Select(candidate => candidate.Track.ExternalId).OrderBy(id => id, StringComparer.Ordinal));
        Assert.DoesNotContain(candidates,
            candidate => candidate.Track.ExternalId is "curSeed0001" or "seedOther01");
    }

    private static CatalogTrackSource Source(
        CatalogTrackItem track,
        string providerId,
        string artist,
        double popularity) => new()
    {
        Track = track,
        Provider = "youtube",
        ProviderTrackId = providerId,
        ChannelId = "ch-" + providerId,
        ChannelTitle = artist,
        TrustLevel = OfficialTrustLevel.ConfirmedOfficial,
        AuthenticityScore = 90,
        PopularityScore = popularity
    };
}
