namespace Listen.Api.Domain;

public class UserTrackSignal
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public int DurationSeconds { get; set; }
    public string? ArtworkUrl { get; set; }

    public int PlayCount { get; set; }
    public int CompletedCount { get; set; }
    public int EarlySkipCount { get; set; }
    public int TotalListenedSeconds { get; set; }
    public bool IsLiked { get; set; }
    public int PlaylistAddCount { get; set; }

    public DateTime LastInteractedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}