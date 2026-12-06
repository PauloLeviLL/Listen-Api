using System.Text.Json.Serialization;

namespace Listen.Api.Infrastructure.Providers;

public sealed record CatalogTrackDto(
    string Provider,
    string ExternalId,
    string Title,
    string Artist,
    string Album,
    int DurationSeconds,
    string? ArtworkUrl,
    string StreamUrl
);

public sealed class AudiusProvider(HttpClient httpClient, IConfiguration configuration)
{
    private readonly string _baseUrl =
        configuration["Audius:BaseUrl"]?.TrimEnd('/') ?? "https://api.audius.co/v1";
    private readonly string _appName =
        configuration["Audius:AppName"] ?? "ListenDesktop";

    public async Task<IReadOnlyList<CatalogTrackDto>> SearchTracksAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var url = $"{_baseUrl}/tracks/search?query={Uri.EscapeDataString(query)}&app_name={Uri.EscapeDataString(_appName)}";
        var response = await httpClient.GetFromJsonAsync<AudiusSearchResponse>(url, cancellationToken);

        if (response?.Data is null)
            return [];

        return response.Data.Select(MapTrack).ToList();
    }

    public async Task<IReadOnlyList<CatalogTrackDto>> GetTrendingAsync(
        CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/tracks/trending?app_name={Uri.EscapeDataString(_appName)}";
        var response = await httpClient.GetFromJsonAsync<AudiusSearchResponse>(url, cancellationToken);

        if (response?.Data is null)
            return [];

        return response.Data.Select(MapTrack).ToList();
    }

    public string BuildStreamUrl(string externalId) =>
        $"{_baseUrl}/tracks/{Uri.EscapeDataString(externalId)}/stream?app_name={Uri.EscapeDataString(_appName)}";

    private CatalogTrackDto MapTrack(AudiusTrackItem item) =>
        new(
            Provider: "audius",
            ExternalId: item.Id,
            Title: item.Title,
            Artist: item.User?.Name ?? "Artista Desconhecido",
            Album: item.Mood ?? "Single",
            DurationSeconds: item.Duration,
            ArtworkUrl: item.Artwork?.Medium ?? item.Artwork?.Small,
            StreamUrl: BuildStreamUrl(item.Id)
        );

    private sealed record AudiusSearchResponse(
        [property: JsonPropertyName("data")] List<AudiusTrackItem>? Data
    );

    private sealed record AudiusTrackItem(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("duration")] int Duration,
        [property: JsonPropertyName("mood")] string? Mood,
        [property: JsonPropertyName("user")] AudiusUser? User,
        [property: JsonPropertyName("artwork")] AudiusArtwork? Artwork
    );

    private sealed record AudiusUser(
        [property: JsonPropertyName("name")] string Name
    );

    private sealed record AudiusArtwork(
        [property: JsonPropertyName("150x150")] string? Small,
        [property: JsonPropertyName("480x480")] string? Medium
    );
}