namespace Listen.Api.Infrastructure.ListenBrainz;

public sealed class ListenBrainzOptions
{
    public const string SectionName = "ListenBrainz";

    public bool TrackRadioEnabled { get; set; }
    public int MaxTrackRadioCandidatesToResolve { get; set; } = 30;
    public string BaseUrl { get; set; } = "https://api.listenbrainz.org";
    public string UserAgentContact { get; set; } = "https://github.com/PauloLeviLL/Listen-Api";
    public string? ApplicationVersion { get; set; }
    public int TimeoutSeconds { get; set; } = 15;
    public int CacheMinutes { get; set; } = 30;
    public int TagRadioCacheMinutes { get; set; } = 360;
    public int ExploreCacheMinutes { get; set; } = 360;
    public int MetadataCacheMinutes { get; set; } = 1440;
    public TimeSpan MinimumRequestInterval { get; set; } = TimeSpan.FromSeconds(1);
    public string Mode { get; set; } = "easy";
    public int MaxSimilarArtists { get; set; } = 15;
    public int MaxRecordingsPerArtist { get; set; } = 5;
    public int PopularityBegin { get; set; } = 0;
    public int PopularityEnd { get; set; } = 100;

    public ListenBrainzRadioQuery GetDefaultQuery() => new(
        Mode,
        MaxSimilarArtists,
        MaxRecordingsPerArtist,
        PopularityBegin,
        PopularityEnd);

    public void Validate()
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("ListenBrainz:BaseUrl must be an absolute HTTPS URL.");

        if (string.IsNullOrWhiteSpace(UserAgentContact))
            throw new InvalidOperationException("ListenBrainz:UserAgentContact must identify a maintainer contact.");
        if (TimeoutSeconds <= 0)
            throw new InvalidOperationException("ListenBrainz:TimeoutSeconds must be greater than zero.");
        if (CacheMinutes < 0)
            throw new InvalidOperationException("ListenBrainz:CacheMinutes cannot be negative.");
        if (TagRadioCacheMinutes < 0)
            throw new InvalidOperationException("ListenBrainz:TagRadioCacheMinutes cannot be negative.");
        if (ExploreCacheMinutes < 0)
            throw new InvalidOperationException("ListenBrainz:ExploreCacheMinutes cannot be negative.");
        if (MetadataCacheMinutes < 0)
            throw new InvalidOperationException("ListenBrainz:MetadataCacheMinutes cannot be negative.");
        if (MinimumRequestInterval < TimeSpan.FromSeconds(1))
            throw new InvalidOperationException("ListenBrainz:MinimumRequestInterval must be at least one second.");
        if (MaxTrackRadioCandidatesToResolve is < 1 or > 100)
            throw new InvalidOperationException("ListenBrainz:MaxTrackRadioCandidatesToResolve must be between 1 and 100.");
        GetDefaultQuery().Validate();
    }
}

public sealed record ListenBrainzRadioQuery(
    string Mode = "easy",
    int MaxSimilarArtists = 10,
    int MaxRecordingsPerArtist = 5,
    int PopularityBegin = 0,
    int PopularityEnd = 100)
{
    public void Validate()
    {
        if (Mode is not ("easy" or "medium" or "hard"))
            throw new ArgumentException("ListenBrainz mode must be easy, medium, or hard.", nameof(Mode));
        if (MaxSimilarArtists is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(MaxSimilarArtists), "Must be between 1 and 100.");
        if (MaxRecordingsPerArtist is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(MaxRecordingsPerArtist), "Must be between 1 and 100.");
        if (PopularityBegin is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(PopularityBegin), "Must be between 0 and 100.");
        if (PopularityEnd is < 0 or > 100 || PopularityBegin >= PopularityEnd)
            throw new ArgumentOutOfRangeException(nameof(PopularityEnd), "Must be between 0 and 100 and greater than PopularityBegin.");
    }
}
