using Listen.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace Listen.Api.Infrastructure.Persistence;

public sealed class ListenDbContext(DbContextOptions<ListenDbContext> options) : DbContext(options)
{
    public DbSet<TrackReference> TrackReferences => Set<TrackReference>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TrackReference>(entity =>
        {
            entity.ToTable("track_references");
            entity.HasKey(x => x.Id);

            entity.Property(x => x.Provider).HasMaxLength(32).IsRequired();
            entity.Property(x => x.ExternalId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Artist).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Album).HasMaxLength(256);
            entity.Property(x => x.ArtworkUrl).HasMaxLength(1024);

            entity.HasIndex(x => new { x.Provider, x.ExternalId }).IsUnique();
        });
    }
}