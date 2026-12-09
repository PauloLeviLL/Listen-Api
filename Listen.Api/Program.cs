using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var jwtSecret = builder.Configuration["Auth:JwtSecret"];
if (string.IsNullOrWhiteSpace(jwtSecret) || jwtSecret.Length < 32)
{
    throw new InvalidOperationException(
        "Configure Auth:JwtSecret (ou Auth__JwtSecret) com pelo menos 32 caracteres antes de iniciar a API.");
}

var jwtIssuer = builder.Configuration["Auth:Issuer"] ?? "Listen.Api";
var jwtAudience = builder.Configuration["Auth:Audience"] ?? "Listen.Clients";

builder.Services.AddDbContext<ListenDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddMemoryCache();

builder.Services.AddHttpClient("Deezer", client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("ListenApi/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All
});

builder.Services.AddHttpClient("MediaLookup", client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en;q=0.8");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
{
    AutomaticDecompression = DecompressionMethods.All
});

builder.Services.AddSingleton<YouTubeProvider>();
builder.Services.AddScoped<TrackRankingService>();
builder.Services.AddScoped<CatalogRepositoryService>();
builder.Services.AddScoped<RecommendationService>();
builder.Services.AddScoped<AuthService>();

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("api", context =>
    {
        var partitionKey = context.User?.Identity?.IsAuthenticated == true
            ? context.User.Identity!.Name ?? context.Connection.RemoteIpAddress?.ToString() ?? "auth"
            : context.Connection.RemoteIpAddress?.ToString() ?? "anon";

        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 120,
            Window = TimeSpan.FromMinutes(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 10
        });
    });
});

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtIssuer,
            ValidAudience = jwtAudience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSecret))
        };
    });

builder.Services.AddAuthorization();

string[] defaultOrigins =
[
    "http://localhost:5173",
    "http://127.0.0.1:5173",
    "http://localhost:1420",
    "http://localhost:3000",
    "http://tauri.localhost",
    "https://tauri.localhost",
    "tauri://localhost"
];

var configuredOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
var allowedOrigins = defaultOrigins
    .Concat(configuredOrigins)
    .Where(origin => !string.IsNullOrWhiteSpace(origin))
    .Distinct(StringComparer.OrdinalIgnoreCase)
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy
            .WithOrigins(allowedOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<ListenDbContext>();
    await db.Database.MigrateAsync();
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

var apiGroup = app.MapGroup(string.Empty).RequireRateLimiting("api");

apiGroup.MapGet("/health", () => Results.Ok(new { status = "ok" }));
apiGroup.MapAuthEndpoints();
apiGroup.MapCatalogEndpoints();
apiGroup.MapLibraryEndpoints();
apiGroup.MapPlaylistEndpoints();
apiGroup.MapRecommendationEndpoints();

app.Run();