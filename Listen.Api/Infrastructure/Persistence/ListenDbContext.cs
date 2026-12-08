using Listen.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Infrastructure.Persistence;

public class ListenDbContext(DbContextOptions<ListenDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<TrackReference> TrackReferences => Set<TrackReference>();
    public DbSet<Playlist> Playlists => Set<Playlist>();
    public DbSet<PlaylistTrack> PlaylistTracks => Set<PlaylistTrack>();
    public DbSet<PlaybackHistoryItem> PlaybackHistory => Set<PlaybackHistoryItem>();
    public DbSet<UserTrackSignal> UserTrackSignals => Set<UserTrackSignal>();
    public DbSet<UserSearchLog> UserSearchLogs => Set<UserSearchLog>();
    public DbSet<UserPlaybackSession> UserPlaybackSessions => Set<UserPlaybackSession>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Name).HasMaxLength(120).IsRequired();
            entity.Property(u => u.Email).HasMaxLength(200).IsRequired();
            entity.Property(u => u.GoogleSubjectId).HasMaxLength(128);
            entity.Property(u => u.AvatarUrl).HasMaxLength(512);

            entity.HasIndex(u => u.Email).IsUnique();
            entity.HasIndex(u => u.GoogleSubjectId).IsUnique();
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

            entity.HasOne(t => t.User)
                .WithMany(u => u.LikedTracks)
                .HasForeignKey(t => t.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Playlist>(entity =>
        {
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Name).HasMaxLength(120).IsRequired();
            entity.Property(p => p.Description).HasMaxLength(500);

            entity.HasOne(p => p.User)
                .WithMany(u => u.Playlists)
                .HasForeignKey(p => p.UserId)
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
    }
}