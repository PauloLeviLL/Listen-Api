namespace Listen.Api.Domain;

public class UserPlaybackSession
{
    public Guid UserId { get; set; }
    public string? CurrentTrackJson { get; set; }
    public double PositionSeconds { get; set; }
    public bool Shuffle { get; set; }
    public string RepeatMode { get; set; } = "off";
    public string QueueJson { get; set; } = "[]";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}
