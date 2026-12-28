using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Services;

internal static class CatalogArtistSearchNormalizedNameBackfill
{
    internal const int BatchSize = 500;

    internal static async Task<int> RunAsync(
        ListenDbContext db,
        ILogger? logger = null,
        CancellationToken ct = default)
    {
        var updated = 0;
        Guid? lastId = null;

        while (true)
        {
            IQueryable<CatalogArtist> query = db.CatalogArtists
                .AsNoTracking()
                .OrderBy(artist => artist.Id);

            if (lastId.HasValue)
                query = query.Where(artist => artist.Id > lastId.Value);

            var batch = await query
                .Select(artist => new ArtistEntry(
                    artist.Id,
                    artist.Name,
                    artist.SearchNormalizedName))
                .Take(BatchSize)
                .ToListAsync(ct);

            if (batch.Count == 0)
                break;

            var pending = new Dictionary<Guid, string>();
            foreach (var entry in batch)
            {
                if (TryComputeNormalizedUpdate(entry.Name, entry.SearchNormalizedName, out var normalized))
                    pending[entry.Id] = normalized;
            }

            if (pending.Count > 0)
            {
                var ids = pending.Keys.ToArray();
                var entities = await db.CatalogArtists
                    .Where(artist => ids.Contains(artist.Id))
                    .ToListAsync(ct);

                foreach (var entity in entities)
                {
                    if (!pending.TryGetValue(entity.Id, out var normalized)
                        || string.Equals(entity.SearchNormalizedName, normalized, StringComparison.Ordinal))
                        continue;

                    entity.SearchNormalizedName = normalized;
                    updated++;
                }

                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }

            lastId = batch[^1].Id;
        }

        await EnsureNotNullConstraintAsync(db, ct);

        if (updated > 0)
        {
            logger?.LogInformation(
                "CatalogArtists search normalization backfill completed updated={UpdatedCount}",
                updated);
        }

        return updated;
    }

    internal static bool TryComputeNormalizedUpdate(
        string name,
        string? currentSearchNormalizedName,
        out string normalized)
    {
        normalized = ArtistNameNormalizer.NormalizeKey(name);
        return !string.Equals(currentSearchNormalizedName, normalized, StringComparison.Ordinal);
    }

    internal static async Task EnsureNotNullConstraintAsync(
        ListenDbContext db,
        CancellationToken ct = default)
    {
        if (!db.Database.IsNpgsql())
            return;

        var nullableStates = await db.Database
            .SqlQueryRaw<int>(
                """
                SELECT CASE WHEN a.attnotnull THEN 0 ELSE 1 END AS "Value"
                FROM pg_attribute a
                INNER JOIN pg_class c ON c.oid = a.attrelid
                INNER JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = current_schema()
                  AND c.relname = 'CatalogArtists'
                  AND a.attname = 'SearchNormalizedName'
                  AND a.attnum > 0
                  AND NOT a.attisdropped
                """)
            .ToListAsync(ct);

        if (nullableStates.Count == 0 || nullableStates[0] == 0)
            return;

        await db.Database.ExecuteSqlRawAsync(
            """ALTER TABLE "CatalogArtists" ALTER COLUMN "SearchNormalizedName" SET NOT NULL""",
            ct);
    }

    private sealed record ArtistEntry(Guid Id, string Name, string? SearchNormalizedName);
}
