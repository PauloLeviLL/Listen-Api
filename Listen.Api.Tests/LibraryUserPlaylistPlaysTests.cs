using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Tests;

public sealed class LibraryUserPlaylistPlaysTests
{
    private static ListenDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"played-playlists-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private sealed class StubCoverStorage : IPlaylistCoverStorage
    {
        public bool IsConfigured => true;

        public string? GetPublicUrl(string? key) =>
            string.IsNullOrWhiteSpace(key) ? null : $"https://cdn.example/{key}";

        public Task UploadAsync(string key, byte[] content, string contentType, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task DeleteAsync(string key, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static async Task<(User Listener, User Other, Playlist OtherPlaylist, Playlist OwnPlaylist)> SeedAsync(ListenDbContext db)
    {
        var listener = new User
        {
            Id = Guid.NewGuid(),
            Username = "listener_user",
            Name = "Listener",
            Email = "listener@example.com"
        };
        var other = new User
        {
            Id = Guid.NewGuid(),
            Username = "creator_user",
            Name = "Creator Display",
            Email = "creator@example.com"
        };
        var otherPlaylist = new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = other.Id,
            Name = "Community Mix",
            CustomCoverKey = "covers/mix.jpg"
        };
        var ownPlaylist = new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = listener.Id,
            Name = "My Own Mix"
        };

        db.Users.AddRange(listener, other);
        db.Playlists.AddRange(otherPlaylist, ownPlaylist);
        await db.SaveChangesAsync();
        return (listener, other, otherPlaylist, ownPlaylist);
    }

    [Fact]
    public async Task RecordAndGetPlayedPlaylists_ReturnsOtherUsersPlayedPlaylistWithCreatorAndCover()
    {
        await using var db = CreateDbContext();
        var (listener, _, otherPlaylist, _) = await SeedAsync(db);

        var recorded = await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, otherPlaylist.Id);
        Assert.True(recorded);

        var result = await LibraryEndpoints.GetPlayedPlaylistsAsync(db, new StubCoverStorage(), listener.Id);

        Assert.Single(result);
        Assert.Equal(otherPlaylist.Id, result[0].Id);
        Assert.Equal("Community Mix", result[0].Name);
        Assert.Equal("Creator Display", result[0].CreatorName);
        Assert.Equal("creator_user", result[0].CreatorUsername);
        Assert.Equal("https://cdn.example/covers/mix.jpg", result[0].CustomCoverUrl);
    }

    [Fact]
    public async Task RecordPlaylistPlay_RepeatedCallUpdatesTimestampWithoutDuplicates()
    {
        await using var db = CreateDbContext();
        var (listener, _, otherPlaylist, _) = await SeedAsync(db);

        await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, otherPlaylist.Id);
        var first = await db.UserPlaylistPlays.SingleAsync();
        first.LastPlayedAtUtc = DateTime.UtcNow.AddHours(-2);
        await db.SaveChangesAsync();
        var previousTimestamp = first.LastPlayedAtUtc;

        await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, otherPlaylist.Id);

        Assert.Equal(1, await db.UserPlaylistPlays.CountAsync());
        var updated = await db.UserPlaylistPlays.SingleAsync();
        Assert.True(updated.LastPlayedAtUtc > previousTimestamp);
    }

    [Fact]
    public async Task RecordPlaylistPlay_IncludesOwnPlaylistAndOtherUsersPlaylist()
    {
        await using var db = CreateDbContext();
        var (listener, _, otherPlaylist, ownPlaylist) = await SeedAsync(db);

        var recordedOwn = await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, ownPlaylist.Id);
        var recordedOther = await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, otherPlaylist.Id);
        Assert.True(recordedOwn);
        Assert.True(recordedOther);

        var result = await LibraryEndpoints.GetPlayedPlaylistsAsync(db, new StubCoverStorage(), listener.Id);
        Assert.Equal(2, result.Count);
        Assert.Contains(result, p => p.Id == ownPlaylist.Id);
        Assert.Contains(result, p => p.Id == otherPlaylist.Id);
    }

    [Fact]
    public async Task RecordPlaylistPlay_ReturnsFalseForNonExistentPlaylist()
    {
        await using var db = CreateDbContext();
        var (listener, _, _, _) = await SeedAsync(db);

        var recorded = await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, Guid.NewGuid());
        Assert.False(recorded);
        Assert.Empty(db.UserPlaylistPlays);
    }

    [Fact]
    public async Task GetPlayedPlaylists_IsolatesUsersAndOrdersByMostRecent()
    {
        await using var db = CreateDbContext();
        var (listener, other, otherPlaylist1, _) = await SeedAsync(db);
        var otherPlaylist2 = new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = other.Id,
            Name = "Newer Mix"
        };
        var thirdUser = new User
        {
            Id = Guid.NewGuid(),
            Username = "third_user",
            Name = "Third",
            Email = "third@example.com"
        };
        db.Playlists.Add(otherPlaylist2);
        db.Users.Add(thirdUser);
        await db.SaveChangesAsync();

        db.UserPlaylistPlays.AddRange(
            new UserPlaylistPlay
            {
                UserId = listener.Id,
                PlaylistId = otherPlaylist1.Id,
                LastPlayedAtUtc = new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc)
            },
            new UserPlaylistPlay
            {
                UserId = listener.Id,
                PlaylistId = otherPlaylist2.Id,
                LastPlayedAtUtc = new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc)
            }
        );
        await db.SaveChangesAsync();

        var listenerResult = await LibraryEndpoints.GetPlayedPlaylistsAsync(db, new StubCoverStorage(), listener.Id);
        var thirdResult = await LibraryEndpoints.GetPlayedPlaylistsAsync(db, new StubCoverStorage(), thirdUser.Id);

        Assert.Equal([otherPlaylist2.Id, otherPlaylist1.Id], listenerResult.Select(p => p.Id));
        Assert.Empty(thirdResult);
    }

    [Fact]
    public async Task GetPlayedPlaylists_NeverReturnsUnplayedOrDeletedPlaylists()
    {
        await using var db = CreateDbContext();
        var (listener, other, otherPlaylist, _) = await SeedAsync(db);
        var unplayed = new Playlist
        {
            Id = Guid.NewGuid(),
            UserId = other.Id,
            Name = "Never Played"
        };
        db.Playlists.Add(unplayed);
        await db.SaveChangesAsync();

        await LibraryEndpoints.RecordPlaylistPlayAsync(db, listener.Id, otherPlaylist.Id);
        db.Playlists.Remove(otherPlaylist);
        await db.SaveChangesAsync();

        var result = await LibraryEndpoints.GetPlayedPlaylistsAsync(db, new StubCoverStorage(), listener.Id);
        Assert.Empty(result);
    }
}
