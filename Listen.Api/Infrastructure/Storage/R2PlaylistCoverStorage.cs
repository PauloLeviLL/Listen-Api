using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Listen.Api.Infrastructure.Storage;

/// <summary>
/// Cliente S3-compatível mínimo (Backblaze B2 / Cloudflare R2) usando HttpClient
/// e assinatura AWS Signature V4 (HMAC-SHA256 nativo), sem dependências NuGet extras.
///
/// Suporta bucket privado gerando URLs pré-assinadas GET (SigV4 Query String Auth)
/// com validade configurável (padrão 7 dias). Se <see cref="PlaylistCoverStorageOptions.PublicBaseUrl"/>
/// for definida, utiliza a URL pública diretamente.
/// </summary>
public sealed partial class R2PlaylistCoverStorage : IPlaylistCoverStorage
{
    private const string ServiceName = "s3";
    private const string Algorithm = "AWS4-HMAC-SHA256";
    private const string UnsignedPayload = "UNSIGNED-PAYLOAD";
    private const int MaxErrorBodyChars = 2048;

    private readonly HttpClient _httpClient;
    private readonly PlaylistCoverStorageOptions _options;
    private readonly TimeProvider _timeProvider;

    public R2PlaylistCoverStorage(
        HttpClient httpClient,
        IOptions<PlaylistCoverStorageOptions> options,
        TimeProvider timeProvider)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public bool IsConfigured => _options.IsConfigured;

    public string? GetPublicUrl(string? objectKey)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
            return null;

        if (_options.HasPublicBaseUrl)
            return _options.BuildPublicUrl(objectKey);

        if (!IsConfigured)
            return null;

        return BuildPresignedGetUrl(objectKey);
    }

    public string BuildPresignedGetUrl(string objectKey)
    {
        EnsureConfigured();

        var endpoint = new Uri(_options.Endpoint.Trim().TrimEnd('/'), UriKind.Absolute);
        var cleanKey = objectKey.Trim().Trim('/');
        var canonicalPath = $"/{EncodePathSegment(_options.Bucket.Trim())}/{EncodeObjectKey(cleanKey)}";

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var region = string.IsNullOrWhiteSpace(_options.Region) ? "auto" : _options.Region.Trim();
        var expiresSeconds = _options.GetClampedExpirySeconds();
        var credentialScope = $"{dateStamp}/{region}/{ServiceName}/aws4_request";
        var credential = $"{_options.AccessKeyId.Trim()}/{credentialScope}";

        // Parâmetros SigV4 obrigatoriamente em ordem alfabética crescente.
        var queryParams = new (string Key, string Value)[]
        {
            ("X-Amz-Algorithm", Algorithm),
            ("X-Amz-Credential", credential),
            ("X-Amz-Date", amzDate),
            ("X-Amz-Expires", expiresSeconds.ToString(CultureInfo.InvariantCulture)),
            ("X-Amz-SignedHeaders", "host")
        };

        var canonicalQueryString = string.Join(
            '&',
            queryParams.Select(p => $"{EncodePathSegment(p.Key)}={EncodePathSegment(p.Value)}"));

        var canonicalHeaders = $"host:{endpoint.Authority}\n";
        const string signedHeaders = "host";

        var canonicalRequest = string.Join('\n',
            "GET",
            canonicalPath,
            canonicalQueryString,
            canonicalHeaders,
            signedHeaders,
            UnsignedPayload);

        var stringToSign = string.Join('\n',
            Algorithm,
            amzDate,
            credentialScope,
            Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));

        var signingKey = DeriveSigningKey(_options.SecretAccessKey.Trim(), dateStamp, region, ServiceName);
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        return $"{endpoint.Scheme}://{endpoint.Authority}{canonicalPath}?{canonicalQueryString}&X-Amz-Signature={signature}";
    }

    public async Task UploadAsync(
        string objectKey,
        byte[] content,
        string contentType,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var endpoint = new Uri(_options.Endpoint.Trim().TrimEnd('/'), UriKind.Absolute);
        var cleanKey = objectKey.Trim().Trim('/');
        var canonicalPath = $"/{EncodePathSegment(_options.Bucket.Trim())}/{EncodeObjectKey(cleanKey)}";
        var requestUri = new Uri($"{endpoint.Scheme}://{endpoint.Authority}{canonicalPath}", UriKind.Absolute);

        using var request = new HttpRequestMessage(HttpMethod.Put, requestUri)
        {
            Content = new ByteArrayContent(content)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        var payloadHash = Sha256Hex(content);
        SignRequest(request, endpoint.Authority, canonicalPath, payloadHash);

        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var s3Code = await TryReadS3ErrorCodeAsync(response, ct);
            throw new InvalidOperationException(BuildStorageErrorMessage("enviar", response.StatusCode, s3Code));
        }
    }

    public async Task DeleteAsync(
        string objectKey,
        CancellationToken ct = default)
    {
        EnsureConfigured();

        var endpoint = new Uri(_options.Endpoint.Trim().TrimEnd('/'), UriKind.Absolute);
        var cleanKey = objectKey.Trim().Trim('/');
        var canonicalPath = $"/{EncodePathSegment(_options.Bucket.Trim())}/{EncodeObjectKey(cleanKey)}";
        var requestUri = new Uri($"{endpoint.Scheme}://{endpoint.Authority}{canonicalPath}", UriKind.Absolute);

        using var request = new HttpRequestMessage(HttpMethod.Delete, requestUri);
        var payloadHash = Sha256Hex([]);
        SignRequest(request, endpoint.Authority, canonicalPath, payloadHash);

        using var response = await _httpClient.SendAsync(request, ct);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return;

        var s3Code = await TryReadS3ErrorCodeAsync(response, ct);
        if (string.Equals(s3Code, "NoSuchKey", StringComparison.OrdinalIgnoreCase))
            return;

        throw new InvalidOperationException(BuildStorageErrorMessage("remover", response.StatusCode, s3Code));
    }

    private void EnsureConfigured()
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException(
                "Armazenamento de capas de playlist não está configurado ou possui URL inválida.");
        }
    }

    private void SignRequest(
        HttpRequestMessage request,
        string hostAuthority,
        string canonicalPath,
        string payloadHash)
    {
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        var amzDate = utcNow.ToString("yyyyMMddTHHmmssZ", CultureInfo.InvariantCulture);
        var dateStamp = utcNow.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var region = string.IsNullOrWhiteSpace(_options.Region) ? "auto" : _options.Region.Trim();

        request.Headers.Host = hostAuthority;
        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var canonicalHeaders =
            $"host:{hostAuthority}\n" +
            $"x-amz-content-sha256:{payloadHash}\n" +
            $"x-amz-date:{amzDate}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";

        var canonicalRequest = string.Join('\n',
            request.Method.Method,
            canonicalPath,
            string.Empty,
            canonicalHeaders,
            signedHeaders,
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/{ServiceName}/aws4_request";
        var stringToSign = string.Join('\n',
            Algorithm,
            amzDate,
            credentialScope,
            Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest)));

        var signingKey = DeriveSigningKey(_options.SecretAccessKey.Trim(), dateStamp, region, ServiceName);
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        var authorization =
            $"{Algorithm} Credential={_options.AccessKeyId.Trim()}/{credentialScope}, " +
            $"SignedHeaders={signedHeaders}, Signature={signature}";

        request.Headers.TryAddWithoutValidation("Authorization", authorization);
    }

    private static async Task<string?> TryReadS3ErrorCodeAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(body))
                return null;

            var snippet = body.Length > MaxErrorBodyChars ? body[..MaxErrorBodyChars] : body;
            var match = S3ErrorCodeRegex().Match(snippet);
            return match.Success ? match.Groups[1].Value.Trim() : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string BuildStorageErrorMessage(string action, HttpStatusCode statusCode, string? s3Code)
    {
        var baseMsg = $"Falha ao {action} capa no armazenamento (HTTP {(int)statusCode})";
        return string.IsNullOrWhiteSpace(s3Code) ? $"{baseMsg}." : $"{baseMsg} [{s3Code}].";
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(Encoding.UTF8.GetBytes($"AWS4{secretKey}"), dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(byte[] key, string data) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    private static string Sha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static string EncodeObjectKey(string key) =>
        string.Join('/', key.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(EncodePathSegment));

    private static string EncodePathSegment(string segment) =>
        Uri.EscapeDataString(segment);

    [GeneratedRegex(@"<Code>\s*([A-Za-z0-9._-]+)\s*</Code>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex S3ErrorCodeRegex();
}
