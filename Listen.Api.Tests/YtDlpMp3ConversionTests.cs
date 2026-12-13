using Listen.Api.Infrastructure.Providers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace Listen.Api.Tests;

public class YtDlpMp3ConversionTests
{
    [Fact]
    public void IsMp3Header_Id3Tag_ReturnsTrue()
    {
        Assert.True(YouTubeProvider.IsMp3Header(new byte[] { (byte)'I', (byte)'D', (byte)'3', 0x00 }));
    }

    [Fact]
    public void IsMp3Header_FrameSync_ReturnsTrue()
    {
        Assert.True(YouTubeProvider.IsMp3Header(new byte[] { 0xFF, 0xFB, 0x90, 0x00 }));
    }

    [Fact]
    public void IsMp3Header_HtmlErrorBody_ReturnsFalse()
    {
        var html = "<!DOCTYPE html><title>403</title>"u8.ToArray();
        Assert.False(YouTubeProvider.IsMp3Header(html));
    }

    [Fact]
    public void IsMp3Header_JsonErrorBody_ReturnsFalse()
    {
        var json = "{\"message\":\"Stream bloqueado\"}"u8.ToArray();
        Assert.False(YouTubeProvider.IsMp3Header(json));
    }

    [Fact]
    public void IsMp3Header_EmptyOrShort_ReturnsFalse()
    {
        Assert.False(YouTubeProvider.IsMp3Header(ReadOnlySpan<byte>.Empty));
        Assert.False(YouTubeProvider.IsMp3Header(new byte[] { 0xFF }));
    }

    [Theory]
    [InlineData("android,web", "android,web")]
    [InlineData("web", "web")]
    [InlineData(" IOS ", "IOS")]
    [InlineData("web; rm -rf /", null)]
    [InlineData("a b", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void SanitizePlayerClient_Allowlist(string? raw, string? expected)
    {
        Assert.Equal(expected, YouTubeProvider.SanitizePlayerClient(raw));
    }

    [Theory]
    [InlineData(null, "default,android,ios")]
    [InlineData("", "default,android,ios")]
    [InlineData("android,web", "android,web,ios")]
    [InlineData("android", "android,ios")]
    [InlineData("ios,android,ios", "ios,android")]
    [InlineData("web; rm -rf /", "default,android,ios")]
    public void ResolvePlayerClientAttempts_BuildsSafeSequence(string? configured, string expected)
    {
        var attempts = YouTubeProvider.ResolvePlayerClientAttempts(configured);
        var joined = string.Join(",", attempts.Select(a => a ?? "default"));
        Assert.Equal(expected, joined);
    }

    [Theory]
    [InlineData("ERROR: [youtube] P1-yeTNVZ1s: Failed to extract any player response")]
    [InlineData("ERROR: [youtube] P1-yeTNVZ1s: Sign in to confirm you're not a bot. Use --cookies.")]
    [InlineData("failed to extract any player response")]
    public void IsPlayerResponseFailure_PlayerResponseErrors_ReturnTrue(string stderr)
    {
        Assert.True(YouTubeProvider.IsPlayerResponseFailure(stderr));
    }

    [Theory]
    [InlineData("ERROR: [youtube] P1-yeTNVZ1s: Video unavailable")]
    [InlineData("ERROR: unable to download video data: HTTP Error 403")]
    [InlineData("")]
    [InlineData(null)]
    public void IsPlayerResponseFailure_OtherErrors_ReturnFalse(string? stderr)
    {
        Assert.False(YouTubeProvider.IsPlayerResponseFailure(stderr));
    }

    [Fact]
    public async Task TryExtractConvertedMp3_MissingBinary_ReturnsNullWithoutThrowing()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"listen-tests-{Guid.NewGuid():N}");
        var missingBinary = Path.Combine(workDir, "yt-dlp-inexistente");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["YtDlp:BinaryPath"] = missingBinary,
                ["YtDlp:WorkDirectory"] = workDir,
                ["YtDlp:DownloadTimeoutSeconds"] = "15"
            })
            .Build();

        using var cache = new MemoryCache(new MemoryCacheOptions());
        var provider = new YouTubeProvider(cache, null, configuration);

        var result = await provider.TryExtractConvertedMp3Async("dQw4w9WgXcQ", CancellationToken.None);

        Assert.Null(result);
        Assert.False(File.Exists(Path.Combine(workDir, "dQw4w9WgXcQ.mp3")));
    }
}
