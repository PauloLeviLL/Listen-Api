using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Listen.Api.Endpoints;

public static partial class PlaybackResolutionEndpoints
{
    private static readonly Regex YouTubeIdRegex = CreateYouTubeIdRegex();

    public static IEndpointRouteBuilder MapPlaybackResolutionEndpoints(
        this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/playback");

        group.MapPost("/resolve", ResolvePlayback)
            .WithName("ResolvePlayback")
            .Produces<PlaybackResolutionDto>(StatusCodes.Status200OK);

        group.MapPost("/availability", CheckAvailability)
            .WithName("CheckTrackAvailability")
            .Produces<TrackAvailabilityDto>(StatusCodes.Status200OK);

        return app;
    }

    internal static IResult ResolvePlayback(PlaybackResolveRequest request)
    {
        var provider = (request.Provider ?? string.Empty).Trim();
        var externalId = (request.ExternalId ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(externalId))
        {
            return Results.Ok(new PlaybackResolutionDto(
                Provider: provider,
                ExternalId: externalId,
                Available: false,
                Modality: "UNAVAILABLE",
                StreamUrl: null,
                EmbedVideoId: null,
                ExpiresAtUtc: null,
                Reason: "Identificador da faixa ausente.",
                DownloadAvailable: false,
                DownloadReason: "Identificador da faixa ausente."
            ));
        }

        // 1. Verifica se há uma streamUrl direta e válida (que não seja o redirect quebrado de /api/catalog/stream/)
        var directStream = NormalizeDirectLicensedStreamUrl(request.StreamUrl);
        if (!string.IsNullOrEmpty(directStream))
        {
            return Results.Ok(new PlaybackResolutionDto(
                Provider: provider,
                ExternalId: externalId,
                Available: true,
                Modality: "LICENSED STREAM",
                StreamUrl: directStream,
                EmbedVideoId: null,
                ExpiresAtUtc: null,
                Reason: null,
                DownloadAvailable: true,
                DownloadReason: null
            ));
        }

        // 2. Verifica se a faixa pode ser reproduzida via YouTube Embed oficial
        var videoId = ExtractYouTubeVideoId(provider, externalId, request.StreamUrl);
        if (!string.IsNullOrEmpty(videoId))
        {
            return Results.Ok(new PlaybackResolutionDto(
                Provider: provider,
                ExternalId: externalId,
                Available: true,
                Modality: "YOUTUBE EMBED",
                StreamUrl: null,
                EmbedVideoId: videoId,
                ExpiresAtUtc: null,
                Reason: null,
                DownloadAvailable: true,
                DownloadReason: null
            ));
        }

        // 3. Sem stream autorizado nem vídeo incorporado válido
        return Results.Ok(new PlaybackResolutionDto(
            Provider: provider,
            ExternalId: externalId,
            Available: false,
            Modality: "UNAVAILABLE",
            StreamUrl: null,
            EmbedVideoId: null,
            ExpiresAtUtc: null,
            Reason: "Nenhuma fonte reproduzível autorizada ou vídeo incorporado disponível para esta faixa.",
            DownloadAvailable: false,
            DownloadReason: "Nenhuma fonte reproduzível autorizada ou vídeo incorporado disponível para esta faixa."
        ));
    }

    internal static IResult CheckAvailability(PlaybackResolveRequest request)
    {
        var provider = (request.Provider ?? string.Empty).Trim();
        var externalId = (request.ExternalId ?? string.Empty).Trim();

        var videoId = ExtractYouTubeVideoId(provider, externalId, request.StreamUrl);
        if (!string.IsNullOrEmpty(videoId))
        {
            return Results.Ok(new TrackAvailabilityDto(
                Provider: provider,
                ExternalId: externalId,
                Available: true,
                Modality: "YOUTUBE EMBED",
                FromLocalDisk: false,
                Reason: null,
                DownloadAvailable: true,
                DownloadReason: null
            ));
        }

        return Results.Ok(new TrackAvailabilityDto(
            Provider: provider,
            ExternalId: externalId,
            Available: false,
            Modality: "UNAVAILABLE",
            FromLocalDisk: false,
            Reason: "A fonte atual não possui autorização offline confirmada.",
            DownloadAvailable: false,
            DownloadReason: "A fonte atual não possui autorização offline confirmada."
        ));
    }

    private static string? NormalizeDirectLicensedStreamUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var trimmed = rawUrl.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        // Ignora URLs internas que apenas redirecionam para o stream bloqueado/instável do YouTube
        if (uri.AbsolutePath.Contains("/api/catalog/stream/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uri.ToString();
    }

    private static string? ExtractYouTubeVideoId(
        string provider,
        string externalId,
        string? streamUrl)
    {
        if (!string.Equals(provider, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidates = new[] { externalId, streamUrl ?? string.Empty };

        foreach (var raw in candidates)
        {
            var candidate = raw.Trim();
            if (string.IsNullOrEmpty(candidate))
            {
                continue;
            }

            if (YouTubeIdRegex.IsMatch(candidate))
            {
                return candidate;
            }

            if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var host = uri.Host.ToLowerInvariant();
            if (host == "youtu.be" || host.EndsWith(".youtu.be", StringComparison.Ordinal))
            {
                var segment = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (!string.IsNullOrEmpty(segment) && YouTubeIdRegex.IsMatch(segment))
                {
                    return segment;
                }
            }

            if (host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal))
            {
                var query = uri.Query.TrimStart('?');
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=', 2);
                    if (kv.Length == 2 && string.Equals(kv[0], "v", StringComparison.OrdinalIgnoreCase))
                    {
                        var vVal = Uri.UnescapeDataString(kv[1]).Trim();
                        if (YouTubeIdRegex.IsMatch(vVal))
                        {
                            return vVal;
                        }
                    }
                }

                var parts = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < parts.Length - 1; i++)
                {
                    var seg = parts[i].ToLowerInvariant();
                    if (seg is "embed" or "v" or "shorts" or "live")
                    {
                        var idPart = parts[i + 1].Trim();
                        if (YouTubeIdRegex.IsMatch(idPart))
                        {
                            return idPart;
                        }
                    }
                }
            }
        }

        return null;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$", RegexOptions.Compiled)]
    private static partial Regex CreateYouTubeIdRegex();
}

public sealed record PlaybackResolveRequest(
    string? Provider,
    string? ExternalId,
    string? Title,
    string? Artist,
    string? Album,
    double? DurationSeconds,
    string? StreamUrl
);

public sealed record PlaybackResolutionDto(
    string Provider,
    string ExternalId,
    bool Available,
    string Modality,
    string? StreamUrl,
    string? EmbedVideoId,
    DateTimeOffset? ExpiresAtUtc,
    string? Reason,
    bool DownloadAvailable = false,
    string? DownloadReason = null
);

public sealed record TrackAvailabilityDto(
    string Provider,
    string ExternalId,
    bool Available,
    string Modality,
    bool FromLocalDisk,
    string? Reason,
    bool DownloadAvailable = false,
    string? DownloadReason = null
);
