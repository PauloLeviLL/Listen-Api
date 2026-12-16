namespace Listen.Api.Domain;

public sealed class UserFollow
{
    public Guid FollowerUserId { get; set; }
    public Guid FollowedUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public User Follower { get; set; } = null!;
    public User Followed { get; set; } = null!;
}
