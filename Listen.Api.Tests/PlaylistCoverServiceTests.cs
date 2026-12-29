using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Listen.Api.Tests;

public sealed class PlaylistCoverServiceTests
{
    private static readonly byte[] ValidPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D
    ];

    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    private static readonly byte[] ValidWebp =
    [
        (byte)'R', (byte)'I', (byte)'F', (byte)'F',
        0x10, 0x00, 0x00, 0x00,
        (byte)'W', (byte)'E', (byte)'B', (byte)'P'
    ];

    private sealed class FakeCoverStorage : IPlaylistCoverStorage
    {
        public bool IsConfigured { get; set; } = true;
        public string PublicBaseUrl { get; set; } = "https://cdn.example.com";
        public List<(string Key, byte[] Content, string ContentType)> Uploaded { get; } = [];
        public List<string> Deleted { get; } = [];
        public Exception? UploadException { get; set; }

        public Task UploadAsync(string objectKey, byte[] content, string contentType, CancellationToken ct = default)
        {
            if (UploadException is not null) throw UploadException;
            Uploaded.Add((objectKey, content, contentType));
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string objectKey, CancellationToken ct = default)
        {
            Deleted.Add(objectKey);
            return Task.CompletedTask;
        }

        public string? GetPublicUrl(string? objectKey) =>
            string.IsNullOrWhiteSpace(objectKey) ? null : $"{PublicBaseUrl.TrimEnd('/')}/{objectKey.TrimStart('/')}";
    }

    private static ListenDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase($"playlist-cover-tests-{Guid.NewGuid():N}")
            .Options;
        return new ListenDbContext(options);
    }

    private static Playlist SeedPlaylist(ListenDbContext db, Guid userId, string? firstTrackArtwork = null, string? customCoverKey = null)
    {
        var playlist = new Playlist
        {
            UserId = userId,
            Name = "Minha Playlist",
            CustomCoverKey = customCoverKey
        };

        if (firstTrackArtwork is not null)
        {
            playlist.Tracks.Add(new PlaylistTrack
            {
                PlaylistId = playlist.Id,
                Position = 0,
                Provider = "youtube",
                ExternalId = "track-1",
                Title = "Musica 1",
                Artist = "Artista 1",
                ArtworkUrl = firstTrackArtwork
            });
        }

        db.Playlists.Add(playlist);
        db.SaveChanges();
        return playlist;
    }

    [Fact]
    public async Task UploadCover_ByOwner_StoresImageUpdatesKeyAndDeletesOldObject()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, userId, "https://tracks.example.com/1.jpg", "playlists/old.jpg");
        var storage = new FakeCoverStorage();
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.UploadCoverAsync(playlist.Id, userId, ValidPng, "image/png");

        Assert.Equal(PlaylistCoverOperationStatus.Ok, result.Status);
        Assert.NotNull(result.Response);
        Assert.Single(storage.Uploaded);
        Assert.Equal("image/png", storage.Uploaded[0].ContentType);
        Assert.EndsWith(".png", storage.Uploaded[0].Key);
        Assert.Equal(["playlists/old.jpg"], storage.Deleted);

        var updated = await db.Playlists.FirstAsync(p => p.Id == playlist.Id);
        Assert.Equal(storage.Uploaded[0].Key, updated.CustomCoverKey);
        Assert.Equal(storage.GetPublicUrl(updated.CustomCoverKey), result.Response!.CustomCoverUrl);
        Assert.Equal(result.Response.CustomCoverUrl, result.Response.CoverUrl);
    }

    [Fact]
    public async Task UploadCover_ByAnotherUser_ReturnsNotFoundWithoutTouchingStorage()
    {
        await using var db = CreateDb();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, ownerId);
        var storage = new FakeCoverStorage();
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.UploadCoverAsync(playlist.Id, otherUserId, ValidJpeg, "image/jpeg");

        Assert.Equal(PlaylistCoverOperationStatus.NotFound, result.Status);
        Assert.Empty(storage.Uploaded);
        Assert.Empty(storage.Deleted);
    }

    [Fact]
    public async Task UploadCover_RejectsInvalidFormatMismatchAndOversizedFile()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, userId);
        var storage = new FakeCoverStorage();
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var invalidBytes = new byte[] { 1, 2, 3, 4, 5 };
        Assert.Equal(
            PlaylistCoverOperationStatus.BadRequest,
            (await service.UploadCoverAsync(playlist.Id, userId, invalidBytes, "image/png")).Status);

        Assert.Equal(
            PlaylistCoverOperationStatus.BadRequest,
            (await service.UploadCoverAsync(playlist.Id, userId, ValidPng, "image/jpeg")).Status);

        var oversized = new byte[PlaylistCoverService.MaxCoverBytes + 1];
        ValidWebp.CopyTo(oversized, 0);
        Assert.Equal(
            PlaylistCoverOperationStatus.BadRequest,
            (await service.UploadCoverAsync(playlist.Id, userId, oversized, "image/webp")).Status);

        Assert.Empty(storage.Uploaded);
    }

    [Fact]
    public async Task UploadCover_WhenStorageFails_DoesNotModifyDatabase()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, userId, customCoverKey: "playlists/keep.jpg");
        var storage = new FakeCoverStorage { UploadException = new IOException("R2 down") };
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.UploadCoverAsync(playlist.Id, userId, ValidWebp, "image/webp");

        Assert.Equal(PlaylistCoverOperationStatus.StorageError, result.Status);
        var reloaded = await db.Playlists.FirstAsync(p => p.Id == playlist.Id);
        Assert.Equal("playlists/keep.jpg", reloaded.CustomCoverKey);
        Assert.Empty(storage.Deleted);
    }

    [Fact]
    public async Task RemoveCover_ClearsKeyDeletesObjectAndFallsBackToFirstTrackArtwork()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, userId, "https://tracks.example.com/first.jpg", "playlists/custom.png");
        var storage = new FakeCoverStorage();
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.RemoveCoverAsync(playlist.Id, userId);

        Assert.Equal(PlaylistCoverOperationStatus.Ok, result.Status);
        Assert.Null(result.Response!.CustomCoverUrl);
        Assert.Equal("https://tracks.example.com/first.jpg", result.Response.CoverUrl);
        Assert.Equal(["playlists/custom.png"], storage.Deleted);
        Assert.Null((await db.Playlists.FirstAsync(p => p.Id == playlist.Id)).CustomCoverKey);
    }

    [Fact]
    public void MapPlaylistDetail_ReturnsConsistentCustomCoverAndEffectiveCover()
    {
        var storage = new FakeCoverStorage();
        var playlist = new Playlist
        {
            UserId = Guid.NewGuid(),
            Name = "Mix",
            CustomCoverKey = "playlists/abc/cover.jpg",
            Tracks =
            [
                new PlaylistTrack
                {
                    Position = 0,
                    Provider = "youtube",
                    ExternalId = "vid-1",
                    Title = "Song",
                    Artist = "Artist",
                    ArtworkUrl = "https://tracks.example.com/art.jpg"
                }
            ]
        };

        var detail = PlaylistEndpoints.MapPlaylistDetail(playlist, "https://api.example.com", storage);
        Assert.Equal("https://cdn.example.com/playlists/abc/cover.jpg", detail.CustomCoverUrl);
        Assert.Equal("https://cdn.example.com/playlists/abc/cover.jpg", detail.CoverUrl);

        playlist.CustomCoverKey = null;
        var detailFallback = PlaylistEndpoints.MapPlaylistDetail(playlist, "https://api.example.com", storage);
        Assert.Null(detailFallback.CustomCoverUrl);
        Assert.Equal("https://tracks.example.com/art.jpg", detailFallback.CoverUrl);
    }

    [Fact]
    public async Task UploadCover_WhenStorageNotConfigured_ReturnsStorageUnavailable()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var playlist = SeedPlaylist(db, userId);
        var storage = new FakeCoverStorage { IsConfigured = false };
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.UploadCoverAsync(playlist.Id, userId, ValidPng, "image/png");

        Assert.Equal(PlaylistCoverOperationStatus.StorageUnavailable, result.Status);
        Assert.Null((await db.Playlists.FirstAsync(p => p.Id == playlist.Id)).CustomCoverKey);
    }
}
