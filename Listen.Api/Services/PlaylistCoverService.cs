using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Services;

public enum PlaylistCoverOperationStatus
{
    Ok,
    NotFound,
    BadRequest,
    Conflict,
    StorageUnavailable,
    StorageError
}

public sealed record PlaylistCoverOperationResult(
    PlaylistCoverOperationStatus Status,
    PlaylistCoverResponse? Response = null,
    string? ErrorMessage = null
);

public sealed record ValidatedCoverImage(
    byte[] Bytes,
    string ContentType,
    string Extension
);

public sealed class PlaylistCoverService
{
    public const int MaxCoverBytes = 5 * 1024 * 1024; // 5 MB
    public const long MaxMultipartRequestBytes = MaxCoverBytes + 128L * 1024L;

    // Usado apenas no fallback de provider não-relacional (ex.: EF Core InMemory em testes).
    // Em PostgreSQL/relacional, a atomicidade é garantida pelo UPDATE condicional no banco.
    private static readonly object InMemoryCasLock = new();

    private readonly ListenDbContext _db;
    private readonly IPlaylistCoverStorage _storage;
    private readonly ILogger<PlaylistCoverService> _logger;

    public PlaylistCoverService(
        ListenDbContext db,
        IPlaylistCoverStorage storage,
        ILogger<PlaylistCoverService> logger)
    {
        _db = db;
        _storage = storage;
        _logger = logger;
    }

    public static async Task<byte[]?> ReadStreamWithLimitAsync(
        Stream stream,
        int maxBytes,
        CancellationToken ct = default)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long totalRead = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
                return null;

            memory.Write(buffer, 0, read);
        }

        return memory.ToArray();
    }

    public static (ValidatedCoverImage? Image, string? Error) ValidateImage(byte[] bytes, string? declaredContentType)
    {
        if (bytes.Length == 0)
            return (null, "A imagem enviada está vazia.");

        if (bytes.Length > MaxCoverBytes)
            return (null, "A imagem excede o limite máximo de 5 MB.");

        var detected = DetectImageFormat(bytes);
        if (detected is null)
            return (null, "Formato de imagem inválido. Envie JPEG, PNG ou WebP.");

        var (contentType, extension) = detected.Value;
        if (!string.IsNullOrWhiteSpace(declaredContentType))
        {
            var normalizedDeclared = declaredContentType.Split(';')[0].Trim().ToLowerInvariant();
            if (normalizedDeclared != contentType &&
                !(normalizedDeclared == "image/jpg" && contentType == "image/jpeg"))
            {
                return (null, "O tipo informado não corresponde ao conteúdo real da imagem.");
            }
        }

        return (new ValidatedCoverImage(bytes, contentType, extension), null);
    }

    public static string GenerateObjectKey(Guid playlistId, string extension) =>
        $"playlists/{playlistId:N}/cover-{Guid.NewGuid():N}.{extension}";

    public async Task<PlaylistCoverOperationResult> UploadCoverAsync(
        Guid playlistId,
        Guid userId,
        byte[] imageBytes,
        string? declaredContentType,
        CancellationToken ct = default)
    {
        var playlist = await _db.Playlists
            .AsNoTracking()
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.Id == playlistId && p.UserId == userId, ct);

        if (playlist is null)
            return new PlaylistCoverOperationResult(PlaylistCoverOperationStatus.NotFound);

        var (validated, validationError) = ValidateImage(imageBytes, declaredContentType);
        if (validated is null)
            return new PlaylistCoverOperationResult(
                PlaylistCoverOperationStatus.BadRequest,
                ErrorMessage: validationError);

        if (!_storage.IsConfigured)
            return new PlaylistCoverOperationResult(
                PlaylistCoverOperationStatus.StorageUnavailable,
                ErrorMessage: "O armazenamento de capas personalizadas não está configurado.");

        var newKey = GenerateObjectKey(playlist.Id, validated.Extension);
        var oldKey = playlist.CustomCoverKey;

        try
        {
            await _storage.UploadAsync(newKey, validated.Bytes, validated.ContentType, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao enviar capa da playlist {PlaylistId}.", playlist.Id);
            return new PlaylistCoverOperationResult(
                PlaylistCoverOperationStatus.StorageError,
                ErrorMessage: "Não foi possível salvar a imagem da capa.");
        }

        var updatedAt = DateTime.UtcNow;
        bool updated;
        try
        {
            updated = await TryCompareAndSetCoverKeyAsync(
                playlistId: playlist.Id,
                userId: userId,
                expectedOldKey: oldKey,
                newKey: newKey,
                updatedAtUtc: updatedAt,
                ct: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Falha ao persistir CustomCoverKey da playlist {PlaylistId}.", playlist.Id);
            await TryDeleteObjectAsync(newKey, ct);
            return new PlaylistCoverOperationResult(
                PlaylistCoverOperationStatus.StorageError,
                ErrorMessage: "Não foi possível atualizar a capa da playlist.");
        }

        if (!updated)
        {
            // Outra operação alterou ou excluiu a playlist: limpa o objeto recém-enviado
            // para não deixar lixo órfão no armazenamento e nunca toca na chave vencedora.
            await TryDeleteObjectAsync(newKey, ct);
            return new PlaylistCoverOperationResult(
                PlaylistCoverOperationStatus.Conflict,
                ErrorMessage: "A capa da playlist foi alterada por outra operação. Tente novamente.");
        }

        if (!string.IsNullOrWhiteSpace(oldKey) && !string.Equals(oldKey, newKey, StringComparison.Ordinal))
        {
            await TryDeleteObjectAsync(oldKey, ct);
        }

        playlist.CustomCoverKey = newKey;
        playlist.UpdatedAtUtc = updatedAt;

        return new PlaylistCoverOperationResult(
            PlaylistCoverOperationStatus.Ok,
            Response: BuildCoverResponse(playlist));
    }

    public async Task<PlaylistCoverOperationResult> RemoveCoverAsync(
        Guid playlistId,
        Guid userId,
        CancellationToken ct = default)
    {
        var playlist = await _db.Playlists
            .AsNoTracking()
            .Include(p => p.Tracks)
            .FirstOrDefaultAsync(p => p.Id == playlistId && p.UserId == userId, ct);

        if (playlist is null)
            return new PlaylistCoverOperationResult(PlaylistCoverOperationStatus.NotFound);

        var oldKey = playlist.CustomCoverKey;
        if (!string.IsNullOrWhiteSpace(oldKey))
        {
            var updatedAt = DateTime.UtcNow;
            var updated = await TryCompareAndSetCoverKeyAsync(
                playlistId: playlist.Id,
                userId: userId,
                expectedOldKey: oldKey,
                newKey: null,
                updatedAtUtc: updatedAt,
                ct: ct);

            if (!updated)
            {
                return new PlaylistCoverOperationResult(
                    PlaylistCoverOperationStatus.Conflict,
                    ErrorMessage: "A capa da playlist foi alterada por outra operação. Tente novamente.");
            }

            playlist.CustomCoverKey = null;
            playlist.UpdatedAtUtc = updatedAt;

            if (_storage.IsConfigured)
            {
                await TryDeleteObjectAsync(oldKey, ct);
            }
        }

        return new PlaylistCoverOperationResult(
            PlaylistCoverOperationStatus.Ok,
            Response: BuildCoverResponse(playlist));
    }

    public async Task TryDeleteObjectAsync(string? objectKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || !_storage.IsConfigured)
            return;

        try
        {
            await _storage.DeleteAsync(objectKey, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Falha ao remover objeto antigo de capa ({ObjectKey}).", objectKey);
        }
    }

    public PlaylistCoverResponse BuildCoverResponse(Playlist playlist)
    {
        var customCoverUrl = _storage.GetPublicUrl(playlist.CustomCoverKey);
        var firstTrackArtwork = playlist.Tracks
            .OrderBy(t => t.Position)
            .Select(t => t.ArtworkUrl)
            .FirstOrDefault(url => !string.IsNullOrWhiteSpace(url));

        return new PlaylistCoverResponse(
            PlaylistId: playlist.Id,
            CustomCoverUrl: customCoverUrl,
            CoverUrl: customCoverUrl ?? firstTrackArtwork,
            UpdatedAtUtc: playlist.UpdatedAtUtc
        );
    }

    private async Task<bool> TryCompareAndSetCoverKeyAsync(
        Guid playlistId,
        Guid userId,
        string? expectedOldKey,
        string? newKey,
        DateTime updatedAtUtc,
        CancellationToken ct)
    {
        if (_db.Database.IsRelational())
        {
            var affected = await _db.Playlists
                .Where(p => p.Id == playlistId && p.UserId == userId && p.CustomCoverKey == expectedOldKey)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.CustomCoverKey, newKey)
                    .SetProperty(p => p.UpdatedAtUtc, updatedAtUtc),
                    ct);
            return affected == 1;
        }

        lock (InMemoryCasLock)
        {
            var tracked = _db.Playlists.FirstOrDefault(p => p.Id == playlistId && p.UserId == userId);
            if (tracked is null || !string.Equals(tracked.CustomCoverKey, expectedOldKey, StringComparison.Ordinal))
                return false;

            tracked.CustomCoverKey = newKey;
            tracked.UpdatedAtUtc = updatedAtUtc;
            _db.SaveChanges();
            return true;
        }
    }

    private static (string ContentType, string Extension)? DetectImageFormat(byte[] bytes)
    {
        // JPEG: FF D8 FF
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return ("image/jpeg", "jpg");

        // PNG: 89 50 4E 47 0D 0A 1A 0A
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return ("image/png", "png");

        // WebP: RIFF....WEBP
        if (bytes.Length >= 12 &&
            bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
            bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            return ("image/webp", "webp");

        return null;
    }
}
