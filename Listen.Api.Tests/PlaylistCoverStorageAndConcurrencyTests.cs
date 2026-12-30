using System.Net;
using System.Security.Cryptography;
using System.Text;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Tests;

public sealed class PlaylistCoverStorageAndConcurrencyTests
{
    private static readonly byte[] ValidPng =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D
    ];

    private sealed class FixedTimeProvider(DateTimeOffset fixedUtc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => fixedUtc;
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class CooldownFakeStorage : IPlaylistCoverStorage
    {
        public bool IsConfigured => true;
        public List<string> UploadedKeys { get; } = [];
        public List<string> DeletedKeys { get; } = [];
        public Exception? DeleteException { get; set; }
        public Func<string, Task>? OnBeforeUploadComplete { get; set; }

        public async Task UploadAsync(string objectKey, byte[] content, string contentType, CancellationToken ct = default)
        {
            if (OnBeforeUploadComplete is not null)
                await OnBeforeUploadComplete(objectKey);

            lock (UploadedKeys)
                UploadedKeys.Add(objectKey);
        }

        public Task DeleteAsync(string objectKey, CancellationToken ct = default)
        {
            if (DeleteException is not null)
                throw DeleteException;

            lock (DeletedKeys)
                DeletedKeys.Add(objectKey);

            return Task.CompletedTask;
        }

        public string? GetPublicUrl(string? objectKey) =>
            string.IsNullOrWhiteSpace(objectKey) ? null : $"https://cdn.example.com/{objectKey.TrimStart('/')}";
    }

    private static PlaylistCoverStorageOptions ValidOptions() => new()
    {
        Endpoint = "https://abc123.r2.cloudflarestorage.com",
        Bucket = "listen-covers",
        AccessKeyId = "AKIAEXAMPLEKEY",
        SecretAccessKey = "SECRETEXAMPLEKEY",
        PublicBaseUrl = "https://cdn.example.com",
        Region = "auto"
    };

    private static ListenDbContext CreateDb(string dbName) =>
        new(new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options);

    [Fact]
    public async Task R2Storage_SignsPutRequestWithExactSigV4Headers()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 29, 20, 0, 0, TimeSpan.Zero);
        HttpRequestMessage? captured = null;
        string? capturedPayloadHash = null;
        string? capturedAuth = null;
        string? capturedDate = null;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            captured = req;
            capturedPayloadHash = req.Headers.GetValues("x-amz-content-sha256").Single();
            capturedAuth = req.Headers.GetValues("Authorization").Single();
            capturedDate = req.Headers.GetValues("x-amz-date").Single();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var options = ValidOptions();
        var storage = new R2PlaylistCoverStorage(
            new HttpClient(handler),
            Options.Create(options),
            new FixedTimeProvider(fixedNow));

        await storage.UploadAsync("playlists/p1/cover 1.png", ValidPng, "image/png");

        var expectedPayloadHash = Convert.ToHexString(SHA256.HashData(ValidPng)).ToLowerInvariant();
        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Put, captured!.Method);
        Assert.Equal("abc123.r2.cloudflarestorage.com", captured.Headers.Host);
        Assert.Equal("20261229T200000Z", capturedDate);
        Assert.Equal(expectedPayloadHash, capturedPayloadHash);
        Assert.Equal("/listen-covers/playlists/p1/cover%201.png", captured.RequestUri!.AbsolutePath);
        Assert.StartsWith(
            "AWS4-HMAC-SHA256 Credential=AKIAEXAMPLEKEY/20261229/auto/s3/aws4_request, SignedHeaders=host;x-amz-content-sha256;x-amz-date, Signature=",
            capturedAuth);
    }

    [Fact]
    public void BuildPublicUrl_ValidatesUrlsAndEncodesSegmentsWithoutDoubleEncoding()
    {
        var opts = ValidOptions();
        opts.PublicBaseUrl = "https://cdn.example.com/assets/";

        Assert.True(opts.IsConfigured);
        Assert.Equal(
            "https://cdn.example.com/assets/playlists/id%201/foto%2Bcapa.png",
            opts.BuildPublicUrl("///playlists//id 1/foto+capa.png"));

        opts.Endpoint = "https://abc123.r2.cloudflarestorage.com/extra-path";
        Assert.False(opts.IsConfigured);

        opts.Endpoint = "ftp://abc123.r2.cloudflarestorage.com";
        Assert.False(opts.IsConfigured);
    }

    [Fact]
    public async Task ReadStreamWithLimit_RejectsStreamExceedingLimit()
    {
        await using var oversized = new MemoryStream(new byte[PlaylistCoverService.MaxCoverBytes + 1]);
        var read = await PlaylistCoverService.ReadStreamWithLimitAsync(
            oversized,
            PlaylistCoverService.MaxCoverBytes);
        Assert.Null(read);

        await using var valid = new MemoryStream(ValidPng);
        var ok = await PlaylistCoverService.ReadStreamWithLimitAsync(
            valid,
            PlaylistCoverService.MaxCoverBytes);
        Assert.Equal(ValidPng, ok);
    }

    [Fact]
    public async Task R2Storage_CapturesS3ErrorCodeFor403And500WithoutLeakingSecrets()
    {
        var handler403 = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = new StringContent("<Error><Code>AccessDenied</Code><Message>Denied</Message></Error>", Encoding.UTF8, "application/xml")
            }));

        var options = ValidOptions();
        var storage403 = new R2PlaylistCoverStorage(
            new HttpClient(handler403),
            Options.Create(options),
            TimeProvider.System);

        var ex403 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage403.UploadAsync("playlists/p1/c.png", ValidPng, "image/png"));
        Assert.Contains("403", ex403.Message);
        Assert.Contains("AccessDenied", ex403.Message);
        Assert.DoesNotContain(options.SecretAccessKey, ex403.Message);
        Assert.DoesNotContain(options.AccessKeyId, ex403.Message);

        var handler500 = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        var storage500 = new R2PlaylistCoverStorage(
            new HttpClient(handler500),
            Options.Create(options),
            TimeProvider.System);

        var ex500 = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage500.UploadAsync("playlists/p1/c.png", ValidPng, "image/png"));
        Assert.Contains("500", ex500.Message);
    }

    [Fact]
    public async Task R2Storage_DeleteNotFoundOrNoSuchKey_IsIdempotent()
    {
        var handler404 = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var storage404 = new R2PlaylistCoverStorage(
            new HttpClient(handler404),
            Options.Create(ValidOptions()),
            TimeProvider.System);
        await storage404.DeleteAsync("playlists/p1/missing.png");

        var handlerNoSuchKey = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("<Error><Code>NoSuchKey</Code></Error>", Encoding.UTF8, "application/xml")
            }));
        var storageNoSuchKey = new R2PlaylistCoverStorage(
            new HttpClient(handlerNoSuchKey),
            Options.Create(ValidOptions()),
            TimeProvider.System);
        await storageNoSuchKey.DeleteAsync("playlists/p1/missing.png");
    }

    [Fact]
    public async Task R2Storage_PreservesTimeoutException()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("Request timed out"));
        var storage = new R2PlaylistCoverStorage(
            new HttpClient(handler),
            Options.Create(ValidOptions()),
            TimeProvider.System);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            storage.UploadAsync("playlists/p1/c.png", ValidPng, "image/png"));
    }

    [Fact]
    public async Task ConcurrentUploads_LoserReceivesConflictAndDeletesOnlyItsOwnObject()
    {
        var dbName = $"concurrent-upload-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        Guid playlistId;

        await using (var seedDb = CreateDb(dbName))
        {
            var playlist = new Playlist { UserId = userId, Name = "Concorrente", CustomCoverKey = "playlists/old.png" };
            seedDb.Playlists.Add(playlist);
            await seedDb.SaveChangesAsync();
            playlistId = playlist.Id;
        }

        await using var dbA = CreateDb(dbName);
        await using var dbB = CreateDb(dbName);
        var storage = new CooldownFakeStorage();
        var winningKey = string.Empty;
        var simulatedRace = false;

        storage.OnBeforeUploadComplete = async key =>
        {
            if (simulatedRace) return;
            simulatedRace = true;

            // Enquanto A faz upload, B vence e atualiza o banco.
            var serviceB = new PlaylistCoverService(dbB, storage, NullLogger<PlaylistCoverService>.Instance);
            var resB = await serviceB.UploadCoverAsync(playlistId, userId, ValidPng, "image/png");
            Assert.Equal(PlaylistCoverOperationStatus.Ok, resB.Status);
            winningKey = (await dbB.Playlists.AsNoTracking().FirstAsync(p => p.Id == playlistId)).CustomCoverKey!;
        };

        var serviceA = new PlaylistCoverService(dbA, storage, NullLogger<PlaylistCoverService>.Instance);
        var resA = await serviceA.UploadCoverAsync(playlistId, userId, ValidPng, "image/png");

        Assert.Equal(PlaylistCoverOperationStatus.Conflict, resA.Status);
        var finalKey = (await CreateDb(dbName).Playlists.AsNoTracking().FirstAsync(p => p.Id == playlistId)).CustomCoverKey;
        Assert.Equal(winningKey, finalKey);
        Assert.DoesNotContain(winningKey, storage.DeletedKeys);
        // A chave antiga foi removida pela vencedora (B) e a chave perdedora de A foi limpa por A.
        Assert.Equal(2, storage.DeletedKeys.Count);
        Assert.Contains("playlists/old.png", storage.DeletedKeys);
    }

    [Fact]
    public async Task UploadAndDeleteRace_RemoveDoesNotDeleteNewlyUploadedCover()
    {
        var dbName = $"concurrent-put-delete-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        Guid playlistId;

        await using (var seedDb = CreateDb(dbName))
        {
            var playlist = new Playlist { UserId = userId, Name = "Corrida PUT/DELETE", CustomCoverKey = "playlists/old.png" };
            seedDb.Playlists.Add(playlist);
            await seedDb.SaveChangesAsync();
            playlistId = playlist.Id;
        }

        await using var dbPut = CreateDb(dbName);
        await using var dbDelete = CreateDb(dbName);
        var storage = new CooldownFakeStorage();
        var raced = false;

        storage.OnBeforeUploadComplete = async _ =>
        {
            if (raced) return;
            raced = true;
            var deleteService = new PlaylistCoverService(dbDelete, storage, NullLogger<PlaylistCoverService>.Instance);
            var delResult = await deleteService.RemoveCoverAsync(playlistId, userId);
            Assert.Equal(PlaylistCoverOperationStatus.Ok, delResult.Status);
        };

        var putService = new PlaylistCoverService(dbPut, storage, NullLogger<PlaylistCoverService>.Instance);
        var putResult = await putService.UploadCoverAsync(playlistId, userId, ValidPng, "image/png");

        Assert.Equal(PlaylistCoverOperationStatus.Conflict, putResult.Status);
        Assert.Null((await CreateDb(dbName).Playlists.AsNoTracking().FirstAsync(p => p.Id == playlistId)).CustomCoverKey);
        Assert.Equal(2, storage.DeletedKeys.Count); // old.png pelo DELETE + key perdedora pelo PUT.
    }

    [Fact]
    public async Task UploadCover_WhenDeletingOldCoverFails_StillReturnsOk()
    {
        var dbName = $"delete-old-fails-{Guid.NewGuid():N}";
        var userId = Guid.NewGuid();
        await using var db = CreateDb(dbName);
        var playlist = new Playlist { UserId = userId, Name = "Teste", CustomCoverKey = "playlists/old.png" };
        db.Playlists.Add(playlist);
        await db.SaveChangesAsync();

        var storage = new CooldownFakeStorage { DeleteException = new IOException("Falha ao deletar antiga") };
        var service = new PlaylistCoverService(db, storage, NullLogger<PlaylistCoverService>.Instance);

        var result = await service.UploadCoverAsync(playlist.Id, userId, ValidPng, "image/png");

        Assert.Equal(PlaylistCoverOperationStatus.Ok, result.Status);
        var storedKey = (await db.Playlists.AsNoTracking().FirstAsync(p => p.Id == playlist.Id)).CustomCoverKey;
        Assert.NotNull(storedKey);
        Assert.NotEqual("playlists/old.png", storedKey);
    }

    [Fact]
    public void BackblazePrivateBucket_IsConfiguredWithoutPublicBaseUrl_AndGeneratesValidPresignedGetUrl()
    {
        var fixedNow = new DateTimeOffset(2026, 12, 29, 21, 0, 0, TimeSpan.Zero);
        var opts = new PlaylistCoverStorageOptions
        {
            Endpoint = "https://s3.us-east-005.backblazeb2.com",
            Bucket = "listen-playlist-covers",
            AccessKeyId = "005testkeyid",
            SecretAccessKey = "K005supersecretappkey",
            PublicBaseUrl = "",
            Region = "us-east-005"
        };

        Assert.True(opts.IsConfigured);
        Assert.False(opts.HasPublicBaseUrl);
        Assert.Equal(604800, opts.GetClampedExpirySeconds());

        var storage = new R2PlaylistCoverStorage(
            new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
            Options.Create(opts),
            new FixedTimeProvider(fixedNow));

        var url = storage.GetPublicUrl("playlists/abc/cover 1.jpg");
        Assert.NotNull(url);
        Assert.StartsWith("https://s3.us-east-005.backblazeb2.com/listen-playlist-covers/playlists/abc/cover%201.jpg?", url);
        Assert.Contains("X-Amz-Algorithm=AWS4-HMAC-SHA256", url);
        Assert.Contains("X-Amz-Credential=005testkeyid%2F20261229%2Fus-east-005%2Fs3%2Faws4_request", url);
        Assert.Contains("X-Amz-Date=20261229T210000Z", url);
        Assert.Contains("X-Amz-Expires=604800", url);
        Assert.Contains("X-Amz-SignedHeaders=host", url);
        Assert.Contains("X-Amz-Signature=", url);
        Assert.DoesNotContain(opts.SecretAccessKey, url);

        // Recálculo independente da assinatura SigV4 para garantir compatibilidade exata.
        var canonicalQuery =
            "X-Amz-Algorithm=AWS4-HMAC-SHA256" +
            "&X-Amz-Credential=005testkeyid%2F20261229%2Fus-east-005%2Fs3%2Faws4_request" +
            "&X-Amz-Date=20261229T210000Z" +
            "&X-Amz-Expires=604800" +
            "&X-Amz-SignedHeaders=host";
        var canonicalRequest =
            "GET\n" +
            "/listen-playlist-covers/playlists/abc/cover%201.jpg\n" +
            canonicalQuery + "\n" +
            "host:s3.us-east-005.backblazeb2.com\n\n" +
            "host\n" +
            "UNSIGNED-PAYLOAD";
        var stringToSign =
            "AWS4-HMAC-SHA256\n" +
            "20261229T210000Z\n" +
            "20261229/us-east-005/s3/aws4_request\n" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        var kDate = HMACSHA256.HashData(Encoding.UTF8.GetBytes("AWS4K005supersecretappkey"), Encoding.UTF8.GetBytes("20261229"));
        var kRegion = HMACSHA256.HashData(kDate, Encoding.UTF8.GetBytes("us-east-005"));
        var kService = HMACSHA256.HashData(kRegion, Encoding.UTF8.GetBytes("s3"));
        var kSigning = HMACSHA256.HashData(kService, Encoding.UTF8.GetBytes("aws4_request"));
        var expectedSig = Convert.ToHexString(HMACSHA256.HashData(kSigning, Encoding.UTF8.GetBytes(stringToSign))).ToLowerInvariant();

        Assert.EndsWith($"&X-Amz-Signature={expectedSig}", url);
    }

    [Fact]
    public void PresignedUrlExpirySeconds_ClampsToValidSigV4Range()
    {
        var opts = ValidOptions();
        opts.PresignedUrlExpirySeconds = 0;
        Assert.Equal(1, opts.GetClampedExpirySeconds());

        opts.PresignedUrlExpirySeconds = 9999999;
        Assert.Equal(604800, opts.GetClampedExpirySeconds());

        opts.PresignedUrlExpirySeconds = 3600;
        Assert.Equal(3600, opts.GetClampedExpirySeconds());
    }

    [Fact]
    public void GetPublicUrl_PrefersPublicBaseUrlWhenConfigured()
    {
        var opts = ValidOptions();
        var storage = new R2PlaylistCoverStorage(
            new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
            Options.Create(opts),
            TimeProvider.System);

        var url = storage.GetPublicUrl("playlists/p1/c.jpg");
        Assert.Equal("https://cdn.example.com/playlists/p1/c.jpg", url);
        Assert.DoesNotContain("X-Amz-Signature", url);
    }
}
