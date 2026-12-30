namespace Listen.Api.Domain;

public class User
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? PasswordHash { get; set; }
    public string? GoogleSubjectId { get; set; }
    public string? AvatarUrl { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public ICollection<TrackReference> LikedTracks { get; set; } = new List<TrackReference>();
    public ICollection<LikedAlbum> LikedAlbums { get; set; } = new List<LikedAlbum>();
    public ICollection<Playlist> Playlists { get; set; } = new List<Playlist>();
    public ICollection<PlaybackHistoryItem> PlaybackHistory { get; set; } = new List<PlaybackHistoryItem>();
    public ICollection<UserPlaylistPlay> PlayedPlaylists { get; set; } = new List<UserPlaylistPlay>();
    public ICollection<UserRecommendationExposure> RecommendationExposures { get; set; } = new List<UserRecommendationExposure>();
    public ICollection<UserRecommendationExposureBatch> RecommendationExposureBatches { get; set; } = new List<UserRecommendationExposureBatch>();
    public ICollection<UserFollow> Following { get; set; } = new List<UserFollow>();
    public ICollection<UserFollow> Followers { get; set; } = new List<UserFollow>();
}
