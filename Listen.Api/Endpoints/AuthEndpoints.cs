
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Listen.Api.Contracts;
using Listen.Api.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Listen.Api.Endpoints;

public static class AuthEndpoints
{
    private const string GoogleStateCookie = "listen_google_oauth_state";
    private const string GoogleCallbackPath = "/api/auth/google/callback";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth");

        group.MapPost("/register", async (
            RegisterRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.RegisterAsync(request, ct);

            return error is not null
                ? Results.BadRequest(new { message = error })
                : Results.Ok(response);
        });

        group.MapPost("/login", async (
            LoginRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.LoginAsync(request, ct);

            return error is not null
                ? Results.Json(
                    new { message = error },
                    statusCode: StatusCodes.Status401Unauthorized)
                : Results.Ok(response);
        });

        group.MapPost("/google", async (
            GoogleLoginRequest request,
            AuthService authService,
            CancellationToken ct) =>
        {
            var (response, error) = await authService.LoginWithGoogleAsync(request, ct);

            return error is not null
                ? Results.BadRequest(new { message = error })
                : Results.Ok(response);
        });

        group.MapGet("/google/start", (
            HttpContext httpContext,
            IConfiguration configuration,
            IWebHostEnvironment environment) =>
        {
            var clientId = configuration["Auth:GoogleClientId"];

            if (string.IsNullOrWhiteSpace(clientId))
            {
                return Results.BadRequest(new
                {
                    message = "Auth:GoogleClientId não configurado na API."
                });
            }

            if (!TryGetGoogleCallbackUri(
                    configuration,
                    environment,
                    out var redirectUri))
            {
                return Results.BadRequest(new
                {
                    message = "Auth:GoogleCallbackUrl não configurado ou inválido na API."
                });
            }

            // State aleatório, individual para cada tentativa de autenticação.
            var state = WebEncoders.Base64UrlEncode(
                RandomNumberGenerator.GetBytes(32));

            var callback = new Uri(redirectUri);

            httpContext.Response.Cookies.Append(
                GoogleStateCookie,
                state,
                new CookieOptions
                {
                    HttpOnly = true,
                    Secure = callback.Scheme == Uri.UriSchemeHttps,
                    SameSite = SameSiteMode.Lax,
                    Path = GoogleCallbackPath,
                    MaxAge = TimeSpan.FromMinutes(10),
                    IsEssential = true
                });

            var query = new Dictionary<string, string?>
            {
                ["client_id"] = clientId,
                ["redirect_uri"] = redirectUri,
                ["response_type"] = "code",
                ["scope"] = "openid email profile",
                ["state"] = state,
                ["access_type"] = "offline",
                ["prompt"] = "select_account"
            };

            var authUrl = QueryHelpers.AddQueryString(
                "https://accounts.google.com/o/oauth2/v2/auth",
                query);

            return Results.Redirect(authUrl);
        });

        group.MapGet("/google/callback", async (
            string? code,
            string? state,
            string? error,
            HttpContext httpContext,
            IConfiguration configuration,
            IWebHostEnvironment environment,
            IHttpClientFactory httpClientFactory,
            AuthService authService,
            CancellationToken ct) =>
        {
            // Recupera e invalida o cookie imediatamente.
            var hasCookie = httpContext.Request.Cookies.TryGetValue(
                GoogleStateCookie,
                out var storedState);

            httpContext.Response.Cookies.Delete(
                GoogleStateCookie,
                new CookieOptions
                {
                    Path = GoogleCallbackPath,
                    Secure = httpContext.Request.IsHttps,
                    SameSite = SameSiteMode.Lax,
                    HttpOnly = true
                });

            // Confere se o state retornado é o mesmo enviado ao Google.
            if (!hasCookie ||
                string.IsNullOrWhiteSpace(storedState) ||
                string.IsNullOrWhiteSpace(state) ||
                !StatesMatch(storedState, state))
            {
                return Results.Content(
                    RenderResultHtml(null, "A validação de segurança do login falhou. Tente novamente."),
                    "text/html; charset=utf-8");
            }

            if (!string.IsNullOrWhiteSpace(error))
            {
                return Results.Content(
                    RenderResultHtml(null, "O Google não concluiu a autenticação."),
                    "text/html; charset=utf-8");
            }

            if (string.IsNullOrWhiteSpace(code))
            {
                return Results.Content(
                    RenderResultHtml(null, "Código de autorização não recebido."),
                    "text/html; charset=utf-8");
            }

            var clientId = configuration["Auth:GoogleClientId"];
            var clientSecret = configuration["Auth:GoogleClientSecret"];

            if (string.IsNullOrWhiteSpace(clientId) ||
                string.IsNullOrWhiteSpace(clientSecret))
            {
                return Results.Content(
                    RenderResultHtml(null, "A configuração OAuth do Google está incompleta na API."),
                    "text/html; charset=utf-8");
            }

            if (!TryGetGoogleCallbackUri(
                    configuration,
                    environment,
                    out var redirectUri))
            {
                return Results.Content(
                    RenderResultHtml(null, "A URL de callback do Google não está configurada corretamente."),
                    "text/html; charset=utf-8");
            }

            var httpClient = httpClientFactory.CreateClient();

            using var tokenResponse = await httpClient.PostAsync(
                "https://oauth2.googleapis.com/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["code"] = code,
                    ["client_id"] = clientId,
                    ["client_secret"] = clientSecret,
                    ["redirect_uri"] = redirectUri,
                    ["grant_type"] = "authorization_code"
                }),
                ct);

            if (!tokenResponse.IsSuccessStatusCode)
            {
                return Results.Content(
                    RenderResultHtml(null, "Falha ao trocar o código OAuth com o Google."),
                    "text/html; charset=utf-8");
            }

            GoogleTokenExchangeResponse? tokenPayload;

            try
            {
                tokenPayload = await tokenResponse.Content
                    .ReadFromJsonAsync<GoogleTokenExchangeResponse>(
                        cancellationToken: ct);
            }
            catch
            {
                tokenPayload = null;
            }

            if (string.IsNullOrWhiteSpace(tokenPayload?.IdToken))
            {
                return Results.Content(
                    RenderResultHtml(null, "O Google não retornou um token de identidade válido."),
                    "text/html; charset=utf-8");
            }

            var (auth, authError) = await authService.LoginWithGoogleAsync(
                new GoogleLoginRequest(tokenPayload.IdToken),
                ct);

            if (authError is not null || auth is null)
            {
                return Results.Content(
                    RenderResultHtml(null, authError ?? "Falha ao autenticar no Listen."),
                    "text/html; charset=utf-8");
            }

            return Results.Content(
                RenderResultHtml(auth.AccessToken, null),
                "text/html; charset=utf-8");
        });

        group.MapGet("/me", async (
            ClaimsPrincipal principal,
            AuthService authService,
            CancellationToken ct) =>
        {
            var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);

            if (!Guid.TryParse(rawId, out var userId))
                return Results.Unauthorized();

            var profile = await authService.GetProfileAsync(userId, ct);

            return profile is null
                ? Results.NotFound()
                : Results.Ok(profile);
        }).RequireAuthorization();

        return app;
    }

    private static bool TryGetGoogleCallbackUri(
        IConfiguration configuration,
        IWebHostEnvironment environment,
        out string callbackUri)
    {
        callbackUri = string.Empty;

        var configuredUri = configuration["Auth:GoogleCallbackUrl"]?.Trim();

        if (string.IsNullOrWhiteSpace(configuredUri) ||
            !Uri.TryCreate(configuredUri, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.AbsolutePath != GoogleCallbackPath ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var isHttps = uri.Scheme == Uri.UriSchemeHttps;

        var isLocalHttp =
            environment.IsDevelopment() &&
            uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase));

        if (!isHttps && !isLocalHttp)
            return false;

        // Mantém exatamente a URL configurada para evitar divergências
        // entre o redirect_uri enviado ao Google e o usado na troca do código.
        callbackUri = configuredUri;

        return true;
    }

    private static bool StatesMatch(string expected, string actual)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(actual);

        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(
                   expectedBytes,
                   actualBytes);
    }

    private sealed record GoogleTokenExchangeResponse(
        [property: JsonPropertyName("id_token")] string? IdToken);

    private static string RenderResultHtml(string? token, string? error)
    {
        var sb = new StringBuilder();

        sb.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>Listen Auth</title></head>");
        sb.Append("<body style=\"background:#0b0b0d;color:#fff;font-family:sans-serif;display:flex;align-items:center;justify-content:center;height:100vh;margin:0;\">");

        if (!string.IsNullOrWhiteSpace(error))
        {
            sb.Append("<div style=\"text-align:center;\"><h2>Falha no login</h2><p>");
            sb.Append(WebUtility.HtmlEncode(error));
            sb.Append("</p></div>");
        }
        else
        {
            var safeToken = token ?? string.Empty;
            var encoded = Uri.EscapeDataString(safeToken);
            var deepLink = $"listen://auth?token={encoded}";
            var htmlAttrLink = WebUtility.HtmlEncode(deepLink);

            var jsEscapedLink = deepLink
                .Replace("\\", "\\\\")
                .Replace("'", "\\'")
                .Replace("\"", "\\\"");

            sb.Append("<div style=\"text-align:center;\">");
            sb.Append("<h2>Login concluído!</h2>");
            sb.Append("<p>Retornando ao Listen...</p>");
            sb.Append($"<a id=\"open-listen-link\" href=\"{htmlAttrLink}\" style=\"color:#fff;display:inline-block;margin-top:8px;\">Abrir Listen</a>");
            sb.Append("<script>");
            sb.Append($"var target = \"{jsEscapedLink}\";");
            sb.Append("try { window.location.replace(target); } catch (_) { window.location.href = target; }");
            sb.Append("setTimeout(function () { var el = document.getElementById('open-listen-link'); if (el) el.click(); }, 150);");
            sb.Append("</script>");
            sb.Append("</div>");
        }

        sb.Append("</body></html>");

        return sb.ToString();
    }
}
