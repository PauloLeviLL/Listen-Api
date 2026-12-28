namespace Listen.Api.Domain;

public enum OfficialTrustLevel
{
    Rejected = 0,
    HighConfidence = 1,
    ConfirmedOfficial = 2
}

public sealed class CatalogArtist
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string NormalizedName { get; set; } = string.Empty;
    public string? SearchNormalizedName { get; set; } = string.Empty;
    public string? MusicBrainzArtistMbid { get; set; }
    public string? OfficialChannelId { get; set; }
    public string? AvatarUrl { get; set; }
    public string? BannerUrl { get; set; }
    public bool Verified { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<CatalogAlbum> Albums { get; set; } = [];
    public ICollection<CatalogTrackItem> Tracks { get; set; } = [];
}

public sealed class CatalogAlbum
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ArtistId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string NormalizedTitle { get; set; } = string.Empty;
    public string? CoverUrl { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public CatalogArtist Artist { get; set; } = null!;
    public ICollection<CatalogTrackItem> Tracks { get; set; } = [];
}

public sealed class CatalogTrackItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ArtistId { get; set; }
    public Guid? AlbumId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string CanonicalKey { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string? CoverUrl { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public CatalogArtist Artist { get; set; } = null!;
    public CatalogAlbum? Album { get; set; }
    public ICollection<CatalogTrackSource> Sources { get; set; } = [];
}

public sealed class CatalogTrackSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TrackId { get; set; }
    public string Provider { get; set; } = "youtube";
    public string ProviderTrackId { get; set; } = string.Empty;
    public string ChannelId { get; set; } = string.Empty;
    public string ChannelTitle { get; set; } = string.Empty;
    public OfficialTrustLevel TrustLevel { get; set; } = OfficialTrustLevel.Rejected;
    public int AuthenticityScore { get; set; }
    public double PopularityScore { get; set; }
    public DateTime LastVerifiedAtUtc { get; set; } = DateTime.UtcNow;

    public CatalogTrackItem Track { get; set; } = null!;
}
