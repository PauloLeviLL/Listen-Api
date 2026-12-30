namespace Listen.Api.Domain;

public class UserPlaylistPlay
{
    public int Id { get; set; }
    public Guid UserId { get; set; }
    public Guid PlaylistId { get; set; }
    public DateTime LastPlayedAtUtc { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
    public Playlist Playlist { get; set; } = null!;
}
