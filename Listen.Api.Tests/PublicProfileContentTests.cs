using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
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
    public async Task LikesAreSeparateFromPlayCountsAndPaginationIsBounded()
    {
        await using var db = NewDb();
        var user = NewUser();
        db.Users.Add(user);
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
        await db.SaveChangesAsync();

        var page = await new PublicProfileContentService(db)
            .GetLikedTracksAsync(user.Username, 5, 500, default);

        Assert.Equal(55, page!.TotalCount);
        Assert.Equal(50, page.Limit);
        Assert.Equal(50, page.Items.Count);
        Assert.Equal("like-49", page.Items[0].ExternalId);
        Assert.DoesNotContain(page.Items, track => track.ExternalId == "popular");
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

        Assert.Equal(1, playlists!.TotalCount);
        var listedPlaylist = Assert.Single(playlists.Items);
        Assert.Equal("Public", listedPlaylist.Name);
        Assert.Equal(1, listedPlaylist.TrackCount);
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
