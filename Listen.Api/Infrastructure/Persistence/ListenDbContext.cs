using Listen.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Infrastructure.Persistence;

public class ListenDbContext(DbContextOptions<ListenDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<TrackReference> TrackReferences => Set<TrackReference>();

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
    }
}