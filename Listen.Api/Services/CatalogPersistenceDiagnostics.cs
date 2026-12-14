using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Listen.Api.Services;

internal static class CatalogPersistenceDiagnostics
{
    private static readonly HashSet<string> CatalogUniqueConstraints = new(StringComparer.Ordinal)
    {
        "IX_CatalogArtists_NormalizedName",
        "IX_CatalogAlbums_ArtistId_NormalizedTitle",
        "IX_CatalogTrackItems_CanonicalKey",
        "IX_CatalogTrackSources_Provider_ProviderTrackId"
    };

    internal static bool IsCatalogUniqueViolation(DbUpdateException exception) =>
        FindPostgresException(exception) is { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } constraintName }
        && CatalogUniqueConstraints.Contains(constraintName);

    internal static void LogFailure(ILogger logger, Exception exception)
    {
        var postgresException = FindPostgresException(exception);
        logger.LogWarning(
            "Catalog stream persistence failed errorType={ErrorType} sqlState={SqlState} constraint={Constraint}",
            exception.GetType().Name,
            postgresException?.SqlState,
            postgresException?.ConstraintName);
    }

    private static PostgresException? FindPostgresException(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgresException)
                return postgresException;
        }

        return null;
    }
}
