using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Serialization;
using Listen.Api.Contracts;
using Listen.Api.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Listen.Api.Endpoints;

public static class AuthEndpoints
{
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
                ? Results.Json(new { message = error }, statusCode: StatusCodes.Status401Unauthorized)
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
            IConfiguration configuration) =>
        {
            var clientId = configuration["Auth:GoogleClientId"];
            if (string.IsNullOrWhiteSpace(clientId))
                return Results.BadRequest(new { message = "Auth:GoogleClientId não configurado na API." });

            var redirectUri = BuildGoogleCallbackUri(httpContext);
            var state = Convert.ToBase64String(Guid.NewGuid().ToByteArray());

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

            var authUrl = QueryHelpers.AddQueryString("https://accounts.google.com/o/oauth2/v2/auth", query);
            return Results.Redirect(authUrl);
        });

        group.MapGet("/google/callback", async (
            string? code,
            string? error,
            HttpContext httpContext,
            IConfiguration configuration,
            IHttpClientFactory httpClientFactory,
            AuthService authService,
            CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(error))
                return Results.Content(
                    RenderResultHtml(null, $"Google retornou erro: {error}"),
                    "text/html; charset=utf-8");

            if (string.IsNullOrWhiteSpace(code))
                return Results.Content(
                    RenderResultHtml(null, "Código de autorização não recebido."),
                    "text/html; charset=utf-8");

            var clientId = configuration["Auth:GoogleClientId"];
            var clientSecret = configuration["Auth:GoogleClientSecret"];
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                return Results.Content(
                    RenderResultHtml(null, "Configure Auth:GoogleClientId e Auth:GoogleClientSecret no ambiente da API."),
                    "text/html; charset=utf-8");

            var redirectUri = BuildGoogleCallbackUri(httpContext);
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
                return Results.Content(
                    RenderResultHtml(null, "Falha ao trocar o código OAuth com o Google."),
                    "text/html; charset=utf-8");

            var tokenPayload = await tokenResponse.Content.ReadFromJsonAsync<GoogleTokenExchangeResponse>(cancellationToken: ct);
            if (string.IsNullOrWhiteSpace(tokenPayload?.IdToken))
                return Results.Content(
                    RenderResultHtml(null, "O Google não retornou id_token."),
                    "text/html; charset=utf-8");

            var (auth, authError) = await authService.LoginWithGoogleAsync(
                new GoogleLoginRequest(tokenPayload.IdToken),
                ct);

            if (authError is not null || auth is null)
                return Results.Content(
                    RenderResultHtml(null, authError ?? "Falha ao autenticar no Listen."),
                    "text/html; charset=utf-8");

            return Results.Content(RenderResultHtml(auth.AccessToken, null), "text/html; charset=utf-8");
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
            return profile is null ? Results.NotFound() : Results.Ok(profile);
        }).RequireAuthorization();

        return app;
    }

    private static string BuildGoogleCallbackUri(HttpContext httpContext)
    {
        var host = httpContext.Request.Host.Host;
        var port = httpContext.Request.Host.Port;
        var authority = port.HasValue ? $"{host}:{port.Value}" : host;
        return $"{httpContext.Request.Scheme}://{authority}/api/auth/google/callback";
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
            sb.Append($"<div style=\"text-align:center;\"><h2>Falha no login</h2><p>{WebUtility.HtmlEncode(error)}</p></div>");
        }
        else
        {
            var safeToken = token ?? string.Empty;
            var encoded = Uri.EscapeDataString(safeToken);
            var deepLink = $"listen://auth?token={encoded}";
            var htmlAttrLink = WebUtility.HtmlEncode(deepLink);
            var jsEscapedLink = deepLink.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\"", "\\\"");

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