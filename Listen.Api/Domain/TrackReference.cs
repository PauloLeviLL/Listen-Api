namespace Listen.Api.Domain;

public sealed class TrackReference
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Provider { get; set; } = "audius";
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string? ArtworkUrl { get; set; }
    public int DurationSeconds { get; set; }
    public bool IsLiked { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}