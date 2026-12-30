using Listen.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Infrastructure.Persistence;

public class ListenDbContext(DbContextOptions<ListenDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<TrackReference> TrackReferences => Set<TrackReference>();
    public DbSet<LikedAlbum> LikedAlbums => Set<LikedAlbum>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistTrack> PlaylistTracks => Set<PlaylistTrack>();
    public DbSet<PlaybackHistoryItem> PlaybackHistory => Set<PlaybackHistoryItem>();
    public DbSet<UserPlaylistPlay> UserPlaylistPlays => Set<UserPlaylistPlay>();
    public DbSet<UserRecommendationExposure> UserRecommendationExposures => Set<UserRecommendationExposure>();
    public DbSet<UserRecommendationExposureBatch> UserRecommendationExposureBatches => Set<UserRecommendationExposureBatch>();
    public DbSet<UserTrackSignal> UserTrackSignals => Set<UserTrackSignal>();
    public DbSet<UserSearchLog> UserSearchLogs => Set<UserSearchLog>();
    public DbSet<UserPlaybackSession> UserPlaybackSessions => Set<UserPlaybackSession>();
    public DbSet<UserFollow> UserFollows => Set<UserFollow>();

    public DbSet<CatalogArtist> CatalogArtists => Set<CatalogArtist>();
    public DbSet<CatalogAlbum> CatalogAlbums => Set<CatalogAlbum>();
    public DbSet<CatalogTrackItem> CatalogTrackItems => Set<CatalogTrackItem>();
    public DbSet<CatalogTrackSource> CatalogTrackSources => Set<CatalogTrackSource>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users", table => table.HasCheckConstraint(
                "CK_Users_Username_Normalized",
                "\"Username\" = lower(\"Username\") AND \"Username\" ~ '^[a-z0-9][a-z0-9_]{1,38}[a-z0-9]$'"));
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Username).HasMaxLength(UsernameRules.MaximumLength).IsRequired();
            entity.Property(u => u.Name).HasMaxLength(120).IsRequired();
            entity.Property(u => u.Email).HasMaxLength(200).IsRequired();
            entity.Property(u => u.GoogleSubjectId).HasMaxLength(128);
            entity.Property(u => u.AvatarUrl).HasMaxLength(512);

            entity.HasIndex(u => u.Email).IsUnique();
            entity.HasIndex(u => u.GoogleSubjectId).IsUnique();
            entity.HasIndex(u => u.Username).IsUnique();
        });

        modelBuilder.Entity<UserFollow>(entity =>
        {
            entity.ToTable("UserFollows", table => table.HasCheckConstraint(
                "CK_UserFollows_NoSelfFollow",
                "\"FollowerUserId\" <> \"FollowedUserId\""));
            entity.HasKey(follow => new { follow.FollowerUserId, follow.FollowedUserId });
            entity.HasIndex(follow => new { follow.FollowedUserId, follow.FollowerUserId });

            entity.HasOne(follow => follow.Follower)
                .WithMany(user => user.Following)
                .HasForeignKey(follow => follow.FollowerUserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(follow => follow.Followed)
                .WithMany(user => user.Followers)
                .HasForeignKey(follow => follow.FollowedUserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrackReference>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Provider).HasMaxLength(40).IsRequired();
            entity.Property(t => t.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(t => t.Title).HasMaxLength(300).IsRequired();
            entity.Property(t => t.Artist).HasMaxLength(200).IsRequired();
            entity.Property(t => t.Album).HasMaxLength(200).IsRequired();
            entity.Property(t => t.ArtworkUrl).HasMaxLength(512);

            entity.HasIndex(t => new { t.UserId, t.Provider, t.ExternalId }).IsUnique();
            entity.HasIndex(t => new { t.UserId, t.CreatedAtUtc });

            entity.HasOne(t => t.User)
                .WithMany(u => u.LikedTracks)
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LikedAlbum>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Provider).HasMaxLength(40).IsRequired();
            entity.Property(a => a.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(a => a.Title).HasMaxLength(250).IsRequired();
            entity.Property(a => a.Artist).HasMaxLength(200).IsRequired();
            entity.Property(a => a.ArtworkUrl).HasMaxLength(512);

            entity.HasIndex(a => new { a.UserId, a.Provider, a.ExternalId }).IsUnique();
            entity.HasIndex(a => new { a.UserId, a.CreatedAtUtc });

            entity.HasOne(a => a.User)
                .WithMany(u => u.LikedAlbums)
                .HasForeignKey(a => a.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Playlist>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Name).HasMaxLength(120).IsRequired();
            entity.Property(p => p.Description).HasMaxLength(500);
            entity.Property(p => p.CustomCoverKey).HasMaxLength(256);
            entity.Property(p => p.IsPublic).HasDefaultValue(false);
            entity.HasIndex(p => p.UserId);
            entity.HasIndex(p => new { p.UserId, p.IsPublic, p.UpdatedAtUtc });

            entity.HasOne(p => p.User)
                .WithMany(u => u.Playlists)
                .HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserPlaylistPlay>(entity =>
        {
            entity.HasKey(pp => pp.Id);
            entity.Property(pp => pp.LastPlayedAtUtc).IsRequired();

            entity.HasIndex(pp => new { pp.UserId, pp.PlaylistId }).IsUnique();
            entity.HasIndex(pp => new { pp.UserId, pp.LastPlayedAtUtc });

            entity.HasOne(pp => pp.User)
                .WithMany(u => u.PlayedPlaylists)
                .HasForeignKey(pp => pp.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(pp => pp.Playlist)
                .WithMany()
                .HasForeignKey(pp => pp.PlaylistId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserRecommendationExposure>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Provider).HasMaxLength(40).IsRequired();
            entity.Property(e => e.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(e => e.ShelfId).HasMaxLength(40).IsRequired();
            entity.Property(e => e.LastShownAtUtc).IsRequired();

            entity.HasIndex(e => new { e.UserId, e.Provider, e.ExternalId, e.ShelfId }).IsUnique();
            entity.HasIndex(e => new { e.UserId, e.LastShownAtUtc });

            entity.HasOne(e => e.User)
                .WithMany(u => u.RecommendationExposures)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserRecommendationExposureBatch>(entity =>
        {
            entity.HasKey(b => b.Id);
            entity.Property(b => b.BatchId).HasMaxLength(64).IsRequired();
            entity.Property(b => b.ShelfId).HasMaxLength(40).IsRequired();
            entity.Property(b => b.PayloadHash).HasMaxLength(64).IsRequired();
            entity.Property(b => b.ProcessedAtUtc).IsRequired();

            entity.HasIndex(b => new { b.UserId, b.BatchId }).IsUnique();
            entity.HasIndex(b => b.ProcessedAtUtc);

            entity.HasOne(b => b.User)
                .WithMany(u => u.RecommendationExposureBatches)
                .HasForeignKey(b => b.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaylistTrack>(entity =>
        {
            entity.HasKey(pt => pt.Id);
            entity.Property(pt => pt.Provider).HasMaxLength(40).IsRequired();
            entity.Property(pt => pt.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(pt => pt.Title).HasMaxLength(300).IsRequired();
            entity.Property(pt => pt.Artist).HasMaxLength(200).IsRequired();
            entity.Property(pt => pt.Album).HasMaxLength(200).IsRequired();
            entity.Property(pt => pt.ArtworkUrl).HasMaxLength(512);

            entity.HasIndex(pt => new { pt.PlaylistId, pt.Provider, pt.ExternalId }).IsUnique();

            entity.HasOne(pt => pt.Playlist)
                .WithMany(p => p.Tracks)
                .HasForeignKey(pt => pt.PlaylistId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaybackHistoryItem>(entity =>
        {
            entity.HasKey(h => h.Id);
            entity.Property(h => h.Provider).HasMaxLength(40).IsRequired();
            entity.Property(h => h.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(h => h.Title).HasMaxLength(300).IsRequired();
            entity.Property(h => h.Artist).HasMaxLength(200).IsRequired();
            entity.Property(h => h.Album).HasMaxLength(200).IsRequired();
            entity.Property(h => h.ArtworkUrl).HasMaxLength(512);

            entity.HasIndex(h => new { h.UserId, h.Provider, h.ExternalId }).IsUnique();
            entity.HasIndex(h => new { h.UserId, h.PlayedAtUtc });

            entity.HasOne(h => h.User)
                .WithMany(u => u.PlaybackHistory)
                .HasForeignKey(h => h.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserTrackSignal>(entity =>
        {
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Provider).HasMaxLength(40).IsRequired();
            entity.Property(s => s.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(s => s.Title).HasMaxLength(300).IsRequired();
            entity.Property(s => s.Artist).HasMaxLength(200).IsRequired();
            entity.Property(s => s.Album).HasMaxLength(200).IsRequired();
            entity.Property(s => s.ArtworkUrl).HasMaxLength(512);

            entity.HasIndex(s => new { s.UserId, s.Provider, s.ExternalId }).IsUnique();
            entity.HasIndex(s => new { s.UserId, s.LastInteractedAtUtc });
            entity.HasIndex(s => new { s.UserId, s.PlayCount });

            entity.HasOne(s => s.User)
                .WithMany()
                .HasForeignKey(s => s.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserSearchLog>(entity =>
        {
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Query).HasMaxLength(200).IsRequired();

            entity.HasIndex(l => new { l.UserId, l.Query }).IsUnique();

            entity.HasOne(l => l.User)
                .WithMany()
                .HasForeignKey(l => l.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserPlaybackSession>(entity =>
        {
            entity.HasKey(ps => ps.UserId);
            entity.Property(ps => ps.RepeatMode).HasMaxLength(16).IsRequired();
            entity.Property(ps => ps.QueueJson).IsRequired();

            entity.HasOne(ps => ps.User)
                .WithMany()
                .HasForeignKey(ps => ps.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CatalogArtist>(entity =>
        {
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Name).HasMaxLength(200).IsRequired();
            entity.Property(a => a.NormalizedName).HasMaxLength(200).IsRequired();
            entity.Property(a => a.SearchNormalizedName).HasMaxLength(200);
            entity.Property(a => a.MusicBrainzArtistMbid).HasMaxLength(36);
            entity.Property(a => a.OfficialChannelId).HasMaxLength(128);
            entity.Property(a => a.AvatarUrl).HasMaxLength(512);
            entity.Property(a => a.BannerUrl).HasMaxLength(512);

            entity.HasIndex(a => a.NormalizedName).IsUnique();
            entity.HasIndex(a => a.SearchNormalizedName);
        });

        modelBuilder.Entity<CatalogAlbum>(entity =>
        {
            entity.HasKey(al => al.Id);
            entity.Property(al => al.Title).HasMaxLength(250).IsRequired();
            entity.Property(al => al.NormalizedTitle).HasMaxLength(250).IsRequired();
            entity.Property(al => al.CoverUrl).HasMaxLength(512);

            entity.HasIndex(al => new { al.ArtistId, al.NormalizedTitle }).IsUnique();

            entity.HasOne(al => al.Artist)
                .WithMany(a => a.Albums)
                .HasForeignKey(al => al.ArtistId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CatalogTrackItem>(entity =>
        {
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Title).HasMaxLength(300).IsRequired();
            entity.Property(t => t.CanonicalKey).HasMaxLength(350).IsRequired();
            entity.Property(t => t.CoverUrl).HasMaxLength(512);

            entity.HasIndex(t => t.CanonicalKey).IsUnique();

            entity.HasOne(t => t.Artist)
                .WithMany(a => a.Tracks)
                .HasForeignKey(t => t.ArtistId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(t => t.Album)
                .WithMany(al => al.Tracks)
                .HasForeignKey(t => t.AlbumId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CatalogTrackSource>(entity =>
        {
            entity.HasKey(src => src.Id);
            entity.Property(src => src.Provider).HasMaxLength(40).IsRequired();
            entity.Property(src => src.ProviderTrackId).HasMaxLength(128).IsRequired();
            entity.Property(src => src.ChannelId).HasMaxLength(128).IsRequired();
            entity.Property(src => src.ChannelTitle).HasMaxLength(200).IsRequired();

            entity.HasIndex(src => new { src.Provider, src.ProviderTrackId }).IsUnique();
            entity.HasIndex(src => new { src.TrackId, src.TrustLevel, src.AuthenticityScore });

            entity.HasOne(src => src.Track)
                .WithMany(t => t.Sources)
                .HasForeignKey(src => src.TrackId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
