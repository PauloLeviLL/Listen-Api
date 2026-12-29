namespace Listen.Api.Infrastructure.Storage;

public sealed class PlaylistCoverStorageOptions
{
    public const string SectionName = "R2";

    public string Endpoint { get; set; } = string.Empty;
    public string Bucket { get; set; } = string.Empty;
    public string AccessKeyId { get; set; } = string.Empty;
    public string SecretAccessKey { get; set; } = string.Empty;
    public string PublicBaseUrl { get; set; } = string.Empty;
    public string Region { get; set; } = "auto";

    public bool IsConfigured =>
        IsValidHttpAbsoluteUri(Endpoint, allowPath: false) &&
        !string.IsNullOrWhiteSpace(Bucket) &&
        !string.IsNullOrWhiteSpace(AccessKeyId) &&
        !string.IsNullOrWhiteSpace(SecretAccessKey) &&
        IsValidHttpAbsoluteUri(PublicBaseUrl, allowPath: true);

    public string? BuildPublicUrl(string? objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey) || !IsValidHttpAbsoluteUri(PublicBaseUrl, allowPath: true))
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
