namespace Listen.Api.Infrastructure.Storage;

public sealed class PlaylistCoverStorageOptions
{
    public const string SectionName = "R2";
    public const int DefaultPresignedUrlExpirySeconds = 7 * 24 * 60 * 60; // 7 dias (máximo SigV4)
    public const int MaxPresignedUrlExpirySeconds = 7 * 24 * 60 * 60;
    public const int MinPresignedUrlExpirySeconds = 1;

    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;
    public string PublicBaseUrl { get; set; } = string.Empty;
    public string Region { get; set; } = "auto";
    public int PresignedUrlExpirySeconds { get; set; } = DefaultPresignedUrlExpirySeconds;

    public bool HasPublicBaseUrl => IsValidHttpAbsoluteUri(PublicBaseUrl, allowPath: true);

    public bool IsConfigured =>
        IsValidHttpAbsoluteUri(Endpoint, allowPath: false) &&
        !string.IsNullOrWhiteSpace(Bucket) &&
        !string.IsNullOrWhiteSpace(AccessKeyId) &&
        !string.IsNullOrWhiteSpace(SecretAccessKey);

    public int GetClampedExpirySeconds() =>
        Math.Clamp(PresignedUrlExpirySeconds, MinPresignedUrlExpirySeconds, MaxPresignedUrlExpirySeconds);

    public string? BuildPublicUrl(string? objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || !HasPublicBaseUrl)
            return null;

        var baseUrl = PublicBaseUrl.Trim().TrimEnd('/');
        var segments = objectKey
            .Trim()
            .Trim('/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);

        var encodedKey = string.Join('/', segments);
        return string.IsNullOrEmpty(encodedKey) ? null : $"{baseUrl}/{encodedKey}";
    }

    internal static bool IsValidHttpAbsoluteUri(string? raw, bool allowPath)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri))
            return false;

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return false;

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;

        if (!allowPath && uri.AbsolutePath != "/" && uri.AbsolutePath != string.Empty)
            return false;

        return true;
    }
}
