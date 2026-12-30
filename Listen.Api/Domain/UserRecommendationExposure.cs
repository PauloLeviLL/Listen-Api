namespace Listen.Api.Domain;

public class UserRecommendationExposure
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Provider { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string ShelfId { get; set; } = string.Empty;
    public int ShownCount { get; set; }
    public DateTime LastShownAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastClickedAtUtc { get; set; }
    public DateTime? LastPlayedAtUtc { get; set; }

    public User User { get; set; } = null!;
}
