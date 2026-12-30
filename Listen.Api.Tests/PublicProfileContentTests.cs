using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Listen.Api.Tests;

public sealed class PublicProfileContentTests
{
    [Fact]
    public async Task TopTracksUsePersistedPlayCountsAndStablePagedOrdering()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);
        db.UserTrackSignals.AddRange(
            Signal(user.Id, "yt", "low", "Low", 2),
            Signal(user.Id, "yt", "z", "Tie Z", 5),
            Signal(user.Id, "yt", "a", "Tie A", 5),
            Signal(user.Id, "yt", "never", "Never played", 0));
        await db.SaveChangesAsync();
        var service = new PublicProfileContentService(db);

        var first = await service.GetTopTracksAsync(user.Username.ToUpperInvariant(), 0, 2, default);
        var second = await service.GetTopTracksAsync(user.Username, 2, 2, default);

        Assert.Equal(3, first!.TotalCount);
        Assert.Equal(new[] { "a", "z" }, first.Items.Select(track => track.ExternalId));
        Assert.Equal(2, first.Limit);
        Assert.Equal("low", second!.Items.Single().ExternalId);
    }

    [Fact]
    public async Task TopTracksCanReturnExactlyFiveWithoutChangingPopularityOrdering()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);
        db.UserTrackSignals.AddRange(
            Signal(user.Id, "yt", "one", "One", 9),
            Signal(user.Id, "yt", "two", "Two", 8),
            Signal(user.Id, "yt", "three", "Three", 7),
            Signal(user.Id, "yt", "four", "Four", 6),
            Signal(user.Id, "yt", "five", "Five", 5),
            Signal(user.Id, "yt", "six", "Six", 4));
        await db.SaveChangesAsync();

        var page = await new PublicProfileContentService(db)
            .GetTopTracksAsync(user.Username, 0, 5, default);

        Assert.Equal(6, page!.TotalCount);
        Assert.Equal(5, page.Limit);
        Assert.Equal(new[] { "one", "two", "three", "four", "five" }, page.Items.Select(track => track.ExternalId));
    }

    [Fact]
    public async Task LikesAreSeparateFromPlayCountsAndPaginationIsBounded()
    {
        await using var db = NewDb();
        var user = NewUser();
        var publicProfile = new User { Username = "another_user", Name = "Another", Email = "private2@example.com" };
        db.Users.AddRange(user, publicProfile);
        db.UserTrackSignals.Add(Signal(user.Id, "yt", "popular", "Popular", 99));
        for (var index = 0; index < 55; index++)
        {
            db.TrackReferences.Add(new TrackReference
            {
                UserId = user.Id, Provider = "yt", ExternalId = $"like-{index:00}",
                Title = $"Like {index}", Artist = "Artist", Album = "Album", DurationSeconds = 120,
                CreatedAtUtc = DateTime.UnixEpoch.AddMinutes(index)
            });
        }
        db.TrackReferences.Add(new TrackReference
        {
            UserId = publicProfile.Id, Provider = "yt", ExternalId = "other-profile-like",
            Title = "Other profile like", Artist = "Artist", Album = "Album", DurationSeconds = 120
        });
        await db.SaveChangesAsync();
        var service = new PublicProfileContentService(db);

        var firstPage = await service.GetLikedTracksAsync(user.Username, 0, 50, default);
        var secondPage = await service.GetLikedTracksAsync(user.Username, 50, 50, default);
        var anotherProfileLikes = await service.GetLikedTracksAsync(publicProfile.Username, 0, 50, default);

        Assert.Equal(55, firstPage!.TotalCount);
        Assert.Equal(50, firstPage.Limit);
        Assert.Equal(50, firstPage.Items.Count);
        Assert.Equal("like-54", firstPage.Items[0].ExternalId);
        Assert.Equal("like-05", firstPage.Items[^1].ExternalId);
        Assert.Equal(5, secondPage!.Items.Count);
        Assert.Equal("like-04", secondPage.Items[0].ExternalId);
        Assert.Equal("like-00", secondPage.Items[^1].ExternalId);
        Assert.Equal(55, firstPage.Items.Concat(secondPage.Items).Select(track => track.ExternalId).Distinct().Count());
        Assert.DoesNotContain(firstPage.Items.Concat(secondPage.Items), track => track.ExternalId == "popular");
        Assert.Equal("other-profile-like", Assert.Single(anotherProfileLikes!.Items).ExternalId);
    }

    [Fact]
    public async Task OnlyPublicPlaylistsAreReturnedAndProfileWithoutContentIsEmpty()
    {
        await using var db = NewDb();
        var user = NewUser();
        var otherUser = new User { Username = "other_user", Name = "Other", Email = "other@example.com" };
        db.Users.AddRange(user, otherUser);
        var publicPlaylist = new Playlist { UserId = user.Id, Name = "Public", IsPublic = true };
        db.Playlists.AddRange(
            publicPlaylist,
            new Playlist { UserId = user.Id, Name = "Private", IsPublic = false });
        db.PlaylistTracks.Add(new PlaylistTrack
        {
            Playlist = publicPlaylist, Position = 0, Provider = "yt", ExternalId = "playlist-track",
            Title = "Included Track", Artist = "Artist", Album = "Album", DurationSeconds = 100
        });
        db.Playlists.Add(new Playlist { UserId = otherUser.Id, Name = "Other public", IsPublic = true });
        await db.SaveChangesAsync();
        var service = new PublicProfileContentService(db);

        var playlists = await service.GetPlaylistsAsync(user.Username, 0, 20, default);
        var tracks = await service.GetTopTracksAsync(user.Username, 0, 20, default);
        var likes = await service.GetLikedTracksAsync(user.Username, 0, 20, default);

        Assert.Equal(2, playlists!.TotalCount);
        Assert.Equal(new[] { "Private", "Public" }, playlists.Items.Select(p => p.Name).OrderBy(n => n).ToArray());
        Assert.Equal(1, playlists.Items.Single(p => p.Name == "Public").TrackCount);
        Assert.DoesNotContain(playlists.Items, p => p.Name == "Other public");
        Assert.Empty(tracks!.Items);
        Assert.Empty(likes!.Items);
    }

    [Fact]
    public async Task UnknownUserReturnsNullForEachPublicContentList()
    {
        await using var db = NewDb();
        var service = new PublicProfileContentService(db);

        Assert.Null(await service.GetTopTracksAsync("missing_01", 0, 20, default));
        Assert.Null(await service.GetLikedTracksAsync("missing_01", 0, 20, default));
        Assert.Null(await service.GetPlaylistsAsync("missing_01", 0, 20, default));
    }

    [Fact]
    public void PublicContractsContainNoAuthenticationFieldsAndPlaylistVisibilityDefaultsPrivate()
    {
        var names = typeof(PublicUserResponse).GetProperties().Select(property => property.Name).ToArray();
        Assert.DoesNotContain("Email", names);
        Assert.DoesNotContain("PasswordHash", names);
        Assert.DoesNotContain("GoogleSubjectId", names);

        using var db = NewDb();
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(Playlist))!;
        var visibility = entity.FindProperty(nameof(Playlist.IsPublic))!;
        Assert.Equal(false, visibility.GetDefaultValue());
    }

    [Fact]
    public async Task PublicPlaylistsResolveCustomCoverUrlAndFallbackToFirstNonEmptyTrackArtwork()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);

        var withCustom = new Playlist
        {
            UserId = user.Id,
            Name = "Com Capa",
            IsPublic = true,
            CustomCoverKey = "playlists/custom/cover.png",
            UpdatedAtUtc = DateTime.UnixEpoch.AddMinutes(2)
        };
        var withFallback = new Playlist
        {
            UserId = user.Id,
            Name = "Sem Capa",
            IsPublic = true,
            UpdatedAtUtc = DateTime.UnixEpoch.AddMinutes(1)
        };
        db.Playlists.AddRange(withCustom, withFallback);
        db.PlaylistTracks.AddRange(
            new PlaylistTrack
            {
                Playlist = withCustom, Position = 0, Provider = "yt", ExternalId = "t1",
                Title = "T1", Artist = "A", Album = "Al", DurationSeconds = 100,
                ArtworkUrl = "https://tracks.test/fallback.jpg"
            },
            new PlaylistTrack
            {
                Playlist = withFallback, Position = 0, Provider = "yt", ExternalId = "t2",
                Title = "T2", Artist = "A", Album = "Al", DurationSeconds = 100,
                ArtworkUrl = ""
            },
            new PlaylistTrack
            {
                Playlist = withFallback, Position = 1, Provider = "yt", ExternalId = "t3",
                Title = "T3", Artist = "A", Album = "Al", DurationSeconds = 100,
                ArtworkUrl = "https://tracks.test/second.jpg"
            });
        await db.SaveChangesAsync();

        var service = new PublicProfileContentService(db, new StubPlaylistCoverStorage());
        var page1 = await service.GetPlaylistsAsync(user.Username, 0, 1, default);
        var page2 = await service.GetPlaylistsAsync(user.Username, 1, 1, default);

        Assert.Equal(2, page1!.TotalCount);
        var customItem = Assert.Single(page1.Items);
        Assert.Equal("https://b2.test/signed/playlists/custom/cover.png", customItem.CustomCoverUrl);
        Assert.Equal("https://b2.test/signed/playlists/custom/cover.png", customItem.CoverUrl);

        var fallbackItem = Assert.Single(page2!.Items);
        Assert.Null(fallbackItem.CustomCoverUrl);
        Assert.Equal("https://tracks.test/second.jpg", fallbackItem.CoverUrl);
    }

    private sealed class StubPlaylistCoverStorage : IPlaylistCoverStorage
    {
        public bool IsConfigured => true;
        public string? GetPublicUrl(string? objectKey) =>
            string.IsNullOrWhiteSpace(objectKey) ? null : $"https://b2.test/signed/{objectKey}";
        public Task UploadAsync(string objectKey, byte[] content, string contentType, CancellationToken ct) =>
            Task.CompletedTask;
        public Task DeleteAsync(string objectKey, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static User NewUser() => new()
    {
        Username = "profile_user", Name = "Display Name", Email = "private@example.com",
        PasswordHash = "secret-hash", GoogleSubjectId = "internal-google-subject"
    };

    private static UserTrackSignal Signal(Guid userId, string provider, string id, string title, int plays) => new()
    {
        UserId = userId, Provider = provider, ExternalId = id, Title = title,
        Artist = "Artist", Album = "Album", DurationSeconds = 180, PlayCount = plays
    };
}
