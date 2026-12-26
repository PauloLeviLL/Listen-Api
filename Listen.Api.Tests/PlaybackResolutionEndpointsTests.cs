using System.Text;
using System.Text.Json;
using Listen.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Listen.Api.Tests;

public class PlaybackResolutionEndpointsTests
{
    // Results.Ok<T> resolve IOptions<JsonOptions> do RequestServices ao executar.
    private static DefaultHttpContext CreateHttpContext()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions();
        services.Configure<JsonOptions>(_ => { });
        var provider = services.BuildServiceProvider();

        return new DefaultHttpContext { RequestServices = provider };
    }
    private static PlaybackResolveRequest Request(string provider, string externalId, string? streamUrl = null) =>
        new(provider, externalId, "Titulo", "Artista", "Album", 200, streamUrl);

    private static async Task<(int StatusCode, JsonElement Body)> ExecuteAsync(IResult result)
    {
        var http = CreateHttpContext();
        var buffer = new MemoryStream();
        http.Response.Body = buffer;

        await result.ExecuteAsync(http);

        buffer.Position = 0;
        using var doc = JsonDocument.Parse(buffer);
        var body = doc.RootElement.Clone();
        return (http.Response.StatusCode, body);
    }

    private static bool GetBool(JsonElement body, string camelName, string pascalName) =>
        body.TryGetProperty(camelName, out var camel) ? camel.GetBoolean() : body.GetProperty(pascalName).GetBoolean();

    private static string GetString(JsonElement body, string camelName, string pascalName) =>
        body.TryGetProperty(camelName, out var camel) ? camel.GetString() ?? "" : body.GetProperty(pascalName).GetString() ?? "";

    private static bool IsNull(JsonElement body, string camelName, string pascalName) =>
        body.TryGetProperty(camelName, out var camel) ? camel.ValueKind == JsonValueKind.Null : body.GetProperty(pascalName).ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task Availability_ValidYouTubeTrack_PreservesEmbedAndAllowsDownload()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.CheckAvailability(Request("youtube", "dQw4w9WgXcQ")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.True(GetBool(body, "available", "Available"));
        Assert.Equal("YOUTUBE EMBED", GetString(body, "modality", "Modality"));
        Assert.True(GetBool(body, "downloadAvailable", "DownloadAvailable"));
        Assert.True(IsNull(body, "downloadReason", "DownloadReason"));
    }

    [Fact]
    public async Task Availability_InvalidTrack_ReturnsUnavailableWithDownloadReason()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.CheckAvailability(Request("youtube", "id-invalido-qualquer")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
        Assert.False(GetBool(body, "downloadAvailable", "DownloadAvailable"));
        Assert.False(string.IsNullOrWhiteSpace(GetString(body, "downloadReason", "DownloadReason")));
    }

    [Fact]
    public async Task Resolve_ValidYouTubeTrack_FillsDownloadEligibilityConsistently()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(Request("youtube", "dQw4w9WgXcQ")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.True(GetBool(body, "available", "Available"));
        Assert.Equal("YOUTUBE EMBED", GetString(body, "modality", "Modality"));
        Assert.True(GetBool(body, "downloadAvailable", "DownloadAvailable"));
        Assert.True(IsNull(body, "downloadReason", "DownloadReason"));
    }

    [Theory]
    [InlineData("https://attacker.example/audio.mp3")]
    [InlineData("https://listen.example/api/catalog/stream/dQw4w9WgXcQ")]
    public async Task Resolve_ClientProvidedStreamUrlIsNeverClassifiedAsLicensed(string streamUrl)
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(Request("deezer", "12345678901", streamUrl)));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
        Assert.True(IsNull(body, "streamUrl", "StreamUrl"));
        Assert.Equal("Nenhuma fonte reproduzível autorizada ou vídeo incorporado disponível para esta faixa.",
            GetString(body, "reason", "Reason"));
    }

    [Fact]
    public async Task Resolve_ValidYouTubeIdentityRemainsEmbedWhenCatalogProxyUrlIsSent()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(
                Request("youtube", "dQw4w9WgXcQ", "https://listen.example/api/catalog/stream/dQw4w9WgXcQ")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.True(GetBool(body, "available", "Available"));
        Assert.Equal("YOUTUBE EMBED", GetString(body, "modality", "Modality"));
        Assert.Equal("dQw4w9WgXcQ", GetString(body, "embedVideoId", "EmbedVideoId"));
        Assert.True(IsNull(body, "streamUrl", "StreamUrl"));
    }

    [Fact]
    public async Task Resolve_StreamUrlCannotSupplyIdentityForYouTubeEmbed()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(
                Request("youtube", "not-a-video-id", "https://youtube.com/watch?v=dQw4w9WgXcQ")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
        Assert.True(IsNull(body, "embedVideoId", "EmbedVideoId"));
    }

    [Fact]
    public async Task Availability_StreamUrlCannotSupplyIdentityOrAvailability()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.CheckAvailability(
                Request("deezer", "12345678901", "https://youtube.com/watch?v=dQw4w9WgXcQ")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
    }

    [Fact]
    public async Task Resolve_DeezerCatalogIdIsNotMisidentifiedAsYouTubeVideoId()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(Request("deezer", "12345678901")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
        Assert.True(IsNull(body, "embedVideoId", "EmbedVideoId"));
    }

    [Fact]
    public async Task Resolve_MissingExternalId_ReturnsUnavailableWithDownloadReason()
    {
        var (status, body) = await ExecuteAsync(
            PlaybackResolutionEndpoints.ResolvePlayback(Request("youtube", "")));

        Assert.Equal(StatusCodes.Status200OK, status);
        Assert.False(GetBool(body, "available", "Available"));
        Assert.Equal("UNAVAILABLE", GetString(body, "modality", "Modality"));
        Assert.False(GetBool(body, "downloadAvailable", "DownloadAvailable"));
        Assert.False(string.IsNullOrWhiteSpace(GetString(body, "downloadReason", "DownloadReason")));
    }

    // Garante que a serialização padrão web expõe o novo contrato em camelCase,
    // que é o formato lido por checkRemoteTrackAvailability no Desktop.
    [Fact]
    public async Task Availability_SerializedJson_UsesCamelCaseDownloadFields()
    {
        var http = CreateHttpContext();
        var buffer = new MemoryStream();
        http.Response.Body = buffer;

        await PlaybackResolutionEndpoints
            .CheckAvailability(Request("youtube", "dQw4w9WgXcQ"))
            .ExecuteAsync(http);

        var json = Encoding.UTF8.GetString(buffer.ToArray());
        Assert.Contains("\"downloadAvailable\":true", json);
        Assert.Contains("\"downloadReason\":null", json);
        Assert.Contains("\"modality\":\"YOUTUBE EMBED\"", json);
    }
}
