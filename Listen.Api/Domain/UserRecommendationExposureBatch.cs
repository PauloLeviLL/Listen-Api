namespace Listen.Api.Domain;

public class UserRecommendationExposureBatch
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string BatchId { get; set; } = string.Empty;
    public string ShelfId { get; set; } = string.Empty;
    public string PayloadHash { get; set; } = string.Empty;
    public DateTime ProcessedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}
