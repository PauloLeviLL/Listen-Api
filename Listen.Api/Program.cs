using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Providers;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<ListenDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));

builder.Services.AddHttpClient<AudiusProvider>();
builder.Services.AddSingleton<YouTubeProvider>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy
            .AllowAnyOrigin()
            .AllowAnyHeader()
            .AllowAnyMethod());
});

var app = builder.Build();

app.UseCors();

app.MapGet("/api/catalog/trending", async (
    YouTubeProvider youtube,
    HttpContext http,
    CancellationToken ct) =>
{
    var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
    var tracks = await youtube.SearchAsync("official audio hits rock mpb", baseUrl, limit: 25, ct);
    return Results.Ok(tracks);
});

app.MapGet("/api/catalog/search", async (
    string? q,
    YouTubeProvider youtube,
    HttpContext http,
    CancellationToken ct) =>
{
    var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
    var tracks = await youtube.SearchAsync(q ?? string.Empty, baseUrl, limit: 25, ct);
    return Results.Ok(tracks);
});

app.MapGet("/api/catalog/stream/{id}", async (
    string id,
    YouTubeProvider youtube,
    CancellationToken ct) =>
{
    var audioUrl = await youtube.GetAudioStreamUrlAsync(id, ct);
    return string.IsNullOrWhiteSpace(audioUrl)
        ? Results.NotFound("Stream de áudio não encontrado.")
        : Results.Redirect(audioUrl);
});

app.MapGet("/api/library/likes", async (
    ListenDbContext db,
    HttpContext http,
    CancellationToken ct) =>
{
    var baseUrl = $"{http.Request.Scheme}://{http.Request.Host}";
    var likes = await db.TrackReferences
        .OrderByDescending(t => t.Id)
        .Select(t => new YouTubeCatalogTrack(
            t.Provider,
            t.ExternalId,
            t.Title,
            t.Artist,
            t.Album,
            t.DurationSeconds,
            t.ArtworkUrl,
            $"{baseUrl}/api/catalog/stream/{t.ExternalId}"
        ))
        .ToListAsync(ct);

    return Results.Ok(likes);
});

app.MapPost("/api/library/likes", async (
    YouTubeCatalogTrack dto,
    ListenDbContext db,
    CancellationToken ct) =>
{
    var existing = await db.TrackReferences
        .FirstOrDefaultAsync(t => t.Provider == dto.Provider && t.ExternalId == dto.ExternalId, ct);

    if (existing is not null)
    {
        db.TrackReferences.Remove(existing);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { externalId = dto.ExternalId, isLiked = false });
    }

    var entity = new TrackReference
    {
        Provider = dto.Provider,
        ExternalId = dto.ExternalId,
        Title = dto.Title,
        Artist = dto.Artist,
        Album = dto.Album,
        DurationSeconds = dto.DurationSeconds,
        ArtworkUrl = dto.ArtworkUrl
    };

    db.TrackReferences.Add(entity);
    await db.SaveChangesAsync(ct);
    return Results.Ok(new { externalId = dto.ExternalId, isLiked = true });
});

app.Run();