using System.Net;
using System.Threading.RateLimiting;
using System.Diagnostics;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Listen.Api.Infrastructure.Security;
using Listen.Api.Infrastructure.Performance;
using Listen.Api.Infrastructure.ListenBrainz;
using Listen.Api.Infrastructure.Storage;
using Listen.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var startupTimer = Stopwatch.StartNew();

var jwtConfig = JwtConfiguration.LoadAndValidate(builder.Configuration);
builder.Services.AddSingleton(jwtConfig);

builder.Services.AddSingleton<DatabaseCommandMetricsInterceptor>();
builder.Services.AddDbContext<ListenDbContext>((services, options) =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"))
        .AddInterceptors(services.GetRequiredService<DatabaseCommandMetricsInterceptor>()));
builder.Services.AddTransient<ExternalHttpMetricsHandler>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<YouTubeRateLimitCircuit>();
builder.Services.AddTransient<YouTubeRateLimitCircuitHandler>();

builder.Services.AddMemoryCache();
builder.Services.AddSingleton<PlaybackEmbedCandidateCache>();
builder.Services.AddSingleton<YouTubeDataApiSearchClient>();
builder.Services.AddSingleton<PlaybackAlternativeResolver>();
builder.Services.AddHttpClient("YouTubeDataApi", client =>
{
    // Aligned with the Data API phase budget (half of PlaybackAlternativeResolver.DefaultSearchTimeout)
    // so an HttpClient timeout leaves the remaining half of the shared budget for the fallback.
    client.Timeout = YouTubeDataApiSearchClient.DefaultHttpTimeout;
    client.DefaultRequestHeaders.UserAgent.ParseAdd("ListenApi/1.0");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
}).ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>();

static SocketsHttpHandler CreatePooledHandler() => new()
{
    AutomaticDecompression = DecompressionMethods.All,
    PooledConnectionLifetime = TimeSpan.FromMinutes(10),
    PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
    MaxConnectionsPerServer = 24
};

builder.Services.AddHttpClient("Deezer", client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("ListenApi/1.0");
}).ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>();

builder.Services.AddHttpClient("MediaLookup", client =>
{
    client.Timeout = TimeSpan.FromSeconds(4);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en;q=0.8");
}).ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>();

builder.Services.AddHttpClient("YoutubeExplode", client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
    client.DefaultRequestHeaders.UserAgent.ParseAdd(
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
    client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR,pt;q=0.9,en;q=0.8");
}).ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>()
    .AddHttpMessageHandler<YouTubeRateLimitCircuitHandler>();

builder.Services.AddOptions<ListenBrainzOptions>()
    .BindConfiguration(ListenBrainzOptions.SectionName)
    .Validate(options =>
    {
        try
        {
            options.Validate();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }, "ListenBrainz configuration is invalid.")
    .ValidateOnStart();
builder.Services.AddSingleton<ListenBrainzRequestGate>(services =>
    new ListenBrainzRequestGate(
        services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ListenBrainzOptions>>().Value.MinimumRequestInterval));
builder.Services.AddHttpClient<ListenBrainzClient>((services, client) =>
{
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ListenBrainzOptions>>().Value;
    client.BaseAddress = new Uri(options.BaseUrl, UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
    var version = typeof(ListenBrainzClient).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    var userAgentVersion = string.IsNullOrWhiteSpace(options.ApplicationVersion)
        ? version
        : options.ApplicationVersion.Trim();
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"Listen/{userAgentVersion} ({options.UserAgentContact})");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
})
    .ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>();
builder.Services.AddTransient<IListenBrainzClient>(sp => sp.GetRequiredService<ListenBrainzClient>());
builder.Services.AddScoped<ITrackRadioCatalogLookup, EfTrackRadioCatalogLookup>();
builder.Services.AddScoped<ListenBrainzTrackRadioDiscovery>();
builder.Services.AddScoped<IListenBrainzTrackRadioSource>(sp => sp.GetRequiredService<ListenBrainzTrackRadioDiscovery>());
builder.Services.AddSingleton<TrackRadioDiscoverySessionStore>();
builder.Services.AddScoped<TrackRadioDiscoveryPipeline>();
builder.Services.AddScoped<TrackRadioBatchSelector>();
builder.Services.AddSingleton<MusicBrainzRequestGate>();
builder.Services.AddScoped<DiscoveryRadarTagSelector>();
builder.Services.AddScoped<DiscoveryRadarService>();
builder.Services.AddHttpClient<MusicBrainzSeedArtistResolver>((services, client) =>
{
    client.BaseAddress = new Uri("https://musicbrainz.org/ws/2/", UriKind.Absolute);
    client.Timeout = TimeSpan.FromSeconds(12);
    var options = services.GetRequiredService<Microsoft.Extensions.Options.IOptions<ListenBrainzOptions>>().Value;
    var version = typeof(MusicBrainzSeedArtistResolver).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    var userAgentVersion = string.IsNullOrWhiteSpace(options.ApplicationVersion) ? version : options.ApplicationVersion.Trim();
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"Listen/{userAgentVersion} ({options.UserAgentContact})");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
})
    .ConfigurePrimaryHttpMessageHandler(CreatePooledHandler)
    .AddHttpMessageHandler<ExternalHttpMetricsHandler>();

builder.Services.AddSingleton<YouTubeProvider>();
builder.Services.AddSingleton<IYouTubeProvider>(sp => sp.GetRequiredService<YouTubeProvider>());
builder.Services.AddScoped<TrackRankingService>();
builder.Services.AddScoped<CatalogRepositoryService>();
builder.Services.AddScoped<RecommendationService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<UserDirectoryService>();
builder.Services.AddScoped<UserFollowService>();
builder.Services.AddScoped<PublicProfileContentService>();
builder.Services.AddOptions<PlaylistCoverStorageOptions>()
    .BindConfiguration(PlaylistCoverStorageOptions.SectionName);
builder.Services.AddHttpClient<R2PlaylistCoverStorage>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(CreatePooledHandler);
builder.Services.AddScoped<IPlaylistCoverStorage>(sp => sp.GetRequiredService<R2PlaylistCoverStorage>());
builder.Services.AddScoped<PlaylistCoverService>();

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
            ValidIssuer = jwtConfig.Issuer,
            ValidAudience = jwtConfig.Audience,
            IssuerSigningKey = jwtConfig.SigningKey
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
            .AllowAnyMethod()
            .WithExposedHeaders("Content-Disposition", "Content-Length", "Content-Type"));
});

var app = builder.Build();

app.UseMiddleware<ApiPerformanceMiddleware>();

using (var scope = app.Services.CreateScope())
  {
      var db = scope.ServiceProvider.GetRequiredService<ListenDbContext>();
      var connectionString = db.Database.GetConnectionString();
      using var lockConnection = new Npgsql.NpgsqlConnection(connectionString);
      await lockConnection.OpenAsync();
      var lockAcquired = false;
      var lockTimeout = TimeSpan.FromSeconds(30);
      var started = DateTime.UtcNow;
      while (!lockAcquired)
      {
          await using var cmd = new Npgsql.NpgsqlCommand("SELECT pg_try_advisory_lock(42424242)", lockConnection);
          lockAcquired = (bool)(await cmd.ExecuteScalarAsync() ?? false);
          if (!lockAcquired)
          {
              if (DateTime.UtcNow - started >= lockTimeout)
                  throw new TimeoutException("Não foi possível adquirir o advisory lock de inicialização.");
              await Task.Delay(250);
          }
      }

      using var protectedCts = new CancellationTokenSource();
      System.Data.StateChangeEventHandler stateChangeHandler = (_, e) =>
      {
          if (e.CurrentState != System.Data.ConnectionState.Open)
              protectedCts.Cancel();
      };
      lockConnection.StateChange += stateChangeHandler;

      Exception? startupException = null;
      try
      {
          await db.Database.MigrateAsync(protectedCts.Token);
          app.Logger.LogInformation("Perf.Startup milestone=database_migration_complete elapsed_ms={ElapsedMs:F1}", startupTimer.Elapsed.TotalMilliseconds);
          await CatalogArtistSearchNormalizedNameBackfill.RunAsync(db, app.Logger, protectedCts.Token);
          await CatalogArtistSearchNormalizedNameBackfill.EnsureNotNullConstraintAsync(db, protectedCts.Token);
      }
      catch (Exception ex)
      {
          startupException = ex;
          throw;
      }
      finally
      {
          lockConnection.StateChange -= stateChangeHandler;

          try
          {
              await using var unlockCmd = new Npgsql.NpgsqlCommand("SELECT pg_advisory_unlock(42424242)", lockConnection);
              var unlocked = (bool)(await unlockCmd.ExecuteScalarAsync() ?? false);
              if (!unlocked)
                  app.Logger.LogWarning("Falha ao liberar o advisory lock de inicialização (chave 42424242).");
          }
          catch (Exception ex)
          {
              app.Logger.LogError(ex, "Exceção ao liberar o advisory lock de inicialização (chave 42424242).");
          }
          if (startupException is not null)
              throw startupException;
      }
  }

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
var apiGroup = app.MapGroup(string.Empty)
    .RequireRateLimiting("api")
    .AddEndpointFilter<SerializationMetricsFilter>();

apiGroup.MapGet("/health", () => Results.Ok(new { status = "ok" }));
apiGroup.MapAuthEndpoints();
apiGroup.MapUserEndpoints();
apiGroup.MapCatalogEndpoints();
apiGroup.MapLibraryEndpoints();
apiGroup.MapPlaylistEndpoints();
apiGroup.MapRecommendationEndpoints();
apiGroup.MapPlaybackResolutionEndpoints();

startupTimer.Stop();
app.Logger.LogInformation("Perf.Startup milestone=ready elapsed_ms={ElapsedMs:F1}", startupTimer.Elapsed.TotalMilliseconds);
app.Run();
