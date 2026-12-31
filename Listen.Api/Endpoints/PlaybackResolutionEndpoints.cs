using System.Text.RegularExpressions;
using Listen.Api.Services;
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

        group.MapPost("/resolve", (PlaybackResolveRequest request, PlaybackEmbedCandidateCache candidateCache) =>
                ResolvePlayback(request, candidateCache))
            .WithName("ResolvePlayback")
            .Produces<PlaybackResolutionDto>(StatusCodes.Status200OK);

        group.MapPost("/resolve-alternatives", async (
                PlaybackResolveAlternativesRequest request,
                HttpContext http,
                PlaybackAlternativeResolver resolver,
                CancellationToken ct) =>
            {
                var validationError = PlaybackAlternativeResolver.ValidateRequest(request);
                if (validationError is not null)
                    return Results.BadRequest(new { message = validationError });

                var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
                var response = await resolver.ResolveAsync(request, baseUrl, ct);
                return Results.Ok(response);
            })
            .WithName("ResolvePlaybackAlternatives")
            .Produces<PlaybackResolveAlternativesResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest);

        group.MapPost("/availability", CheckAvailability)
            .WithName("CheckTrackAvailability")
            .Produces<TrackAvailabilityDto>(StatusCodes.Status200OK);

        return app;
    }

    internal static IResult ResolvePlayback(PlaybackResolveRequest request) =>
        ResolvePlayback(request, candidateCache: null);

    internal static IResult ResolvePlayback(
        PlaybackResolveRequest request,
        PlaybackEmbedCandidateCache? candidateCache)
    {
        var provider = (request.Provider ?? string.Empty).Trim();
        var externalId = (request.ExternalId ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(externalId))
        {
            return Results.Ok(UnavailableResolution(
                provider,
                externalId,
                "Identificador da faixa ausente."));
        }

        // StreamUrl é legado e vem do cliente; não comprova autorização nem identidade.
        // A API não possui uma fonte licenciada integrada para resolver uma stream direta.
        var videoId = ExtractYouTubeVideoId(provider, externalId);
        if (!string.IsNullOrEmpty(videoId))
        {
            var alternatives = candidateCache?.GetAlternatives(
                videoId,
                request.Title,
                request.Artist,
                request.DurationSeconds);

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
                DownloadReason: null,
                EmbedCandidates: alternatives is { Count: > 0 } ? alternatives : null
            ));
        }

        return Results.Ok(UnavailableResolution(
            provider,
            externalId,
            "Nenhuma fonte reproduzível autorizada ou vídeo incorporado disponível para esta faixa."));
    }

    private static PlaybackResolutionDto UnavailableResolution(
        string provider,
        string externalId,
        string reason) => new(
            Provider: provider,
            ExternalId: externalId,
            Available: false,
            Modality: "UNAVAILABLE",
            StreamUrl: null,
            EmbedVideoId: null,
            ExpiresAtUtc: null,
            Reason: reason,
            DownloadAvailable: false,
            DownloadReason: reason);

    internal static IResult CheckAvailability(PlaybackResolveRequest request)
    {
        var provider = (request.Provider ?? string.Empty).Trim();
        var externalId = (request.ExternalId ?? string.Empty).Trim();

        var videoId = ExtractYouTubeVideoId(provider, externalId);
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

    internal static string? ExtractYouTubeVideoId(
        string provider,
        string externalId)
    {
        if (!string.Equals(provider, "youtube", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var candidates = new[] { externalId };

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

public sealed record PlaybackResolveAlternativesRequest(
    string? Provider,
    string? ExternalId,
    string? Title,
    string? Artist,
    string? Album = null,
    double? DurationSeconds = null,
    IReadOnlyList<string>? VideoIdsAlreadyTried = null
);

public sealed record PlaybackResolveAlternativesResponse(
    string Provider,
    string ExternalId,
    IReadOnlyList<PlaybackEmbedCandidateDto> EmbedCandidates
);

public sealed record PlaybackEmbedCandidateDto(
    string VideoId,
    int Rank,
    bool? Embeddable = null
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
    string? DownloadReason = null,
    IReadOnlyList<PlaybackEmbedCandidateDto>? EmbedCandidates = null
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
