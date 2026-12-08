namespace Listen.Api.Domain;

public class UserSearchLog
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public string Query { get; set; } = string.Empty;
    public int SearchCount { get; set; } = 1;
    public DateTime SearchedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}