using System.Data.Common;
using Listen.Api.Domain;
using Listen.Api.Endpoints;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Listen.Api.Tests;

/// <summary>
/// Testes de integração em PostgreSQL real para idempotência e concorrência de exposições.
///
/// Requer a variável de ambiente <c>LISTEN_TEST_POSTGRES_CONNECTION</c> apontando para
/// um banco PostgreSQL ISOLADO de testes (nunca produção).
/// Quando ausente, os testes são ignorados explicitamente via <see cref="PostgresFactAttribute"/>.
/// </summary>
public sealed class RecommendationExposurePostgresIntegrationTests
{
    private const string ConnectionStringEnvVar = "LISTEN_TEST_POSTGRES_CONNECTION";

    public sealed class PostgresFactAttribute : FactAttribute
    {
        public PostgresFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringEnvVar)))
            {
                Skip = $"Defina {ConnectionStringEnvVar} com um PostgreSQL isolado para executar testes SQL reais.";
            }
        }
    }

    private static readonly HashSet<string> AllowedTestHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "127.0.0.1",
        "::1"
    };

    private const string AllowedTestDatabase = "listen_test";

    private static string GetConnectionString()
    {
        var raw = Environment.GetEnvironmentVariable(ConnectionStringEnvVar)
                  ?? throw new InvalidOperationException($"Variável {ConnectionStringEnvVar} não configurada.");

        var builder = new NpgsqlConnectionStringBuilder(raw);
        var host = builder.Host?.Trim() ?? string.Empty;
        var database = builder.Database?.Trim() ?? string.Empty;

        if (!AllowedTestHosts.Contains(host))
        {
            throw new InvalidOperationException(
                $"Host não permitido em {ConnectionStringEnvVar}. Use apenas localhost, 127.0.0.1 ou ::1.");
        }

        if (!string.Equals(database, AllowedTestDatabase, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Database não permitido em {ConnectionStringEnvVar}. Use exatamente '{AllowedTestDatabase}'.");
        }

        return builder.ConnectionString;
    }

    private static async Task<T[]> RunConcurrentlyAsync<T>(
        Func<ListenDbContext, CancellationToken, Task<T>> operation1,
        Func<ListenDbContext, CancellationToken, Task<T>> operation2)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ready1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<T> RunOne(
            TaskCompletionSource ownReady,
            Func<ListenDbContext, CancellationToken, Task<T>> op)
        {
            await using var db = CreateDbContext();
            try
            {
                await db.Database.OpenConnectionAsync(cts.Token);
                ownReady.TrySetResult();
            }
            catch (Exception ex)
            {
                ownReady.TrySetException(ex);
                startGate.TrySetCanceled(cts.Token);
                throw;
            }

            await startGate.Task.WaitAsync(cts.Token);
            return await op(db, cts.Token);
        }

        var t1 = Task.Run(() => RunOne(ready1, operation1), cts.Token);
        var t2 = Task.Run(() => RunOne(ready2, operation2), cts.Token);

        try
        {
            await Task.WhenAll(ready1.Task, ready2.Task).WaitAsync(cts.Token);
            startGate.TrySetResult();
        }
        catch
        {
            startGate.TrySetCanceled(cts.Token);
            throw;
        }
        finally
        {
            startGate.TrySetCanceled(cts.Token);
        }

        return await Task.WhenAll(t1, t2).WaitAsync(cts.Token);
    }

    private static ListenDbContext CreateDbContext(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<ListenDbContext>()
            .UseNpgsql(GetConnectionString());
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new ListenDbContext(builder.Options);
    }

    private sealed class FailOnExposureUpsertInterceptor(int failOnAttempt) : DbCommandInterceptor
    {
        private int _exposureInsertAttempts;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("\"UserRecommendationExposures\"", StringComparison.Ordinal))
            {
                var attempt = Interlocked.Increment(ref _exposureInsertAttempts);
                if (attempt == failOnAttempt)
                    throw new InvalidOperationException($"Falha simulada no upsert #{attempt} de UserRecommendationExposures.");
            }
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task<(Guid UserId, List<Guid> CreatedUsers)> SeedUsersAsync(int count = 1)
    {
        await using var db = CreateDbContext();
        await db.Database.MigrateAsync();

        var ids = new List<Guid>(count);
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid();
            db.Users.Add(new User
            {
                Id = id,
                Username = $"exp_{id:N}"[..20],
                Email = $"exp_{id:N}@test.local",
                CreatedAtUtc = DateTime.UtcNow
            });
            ids.Add(id);
        }
        await db.SaveChangesAsync();
        return (ids[0], ids);
    }

    private static async Task CleanupUsersAsync(IEnumerable<Guid> userIds)
    {
        var ids = userIds.ToList();
        if (ids.Count == 0) return;
        await using var db = CreateDbContext();
        await db.Users.Where(u => ids.Contains(u.Id)).ExecuteDeleteAsync();
    }

    // A. Mesmo usuário, mesmo batchId e mesmo payload -> Processed depois Duplicate (204).
    [PostgresFact]
    public async Task ScenarioA_IdempotentRetryDoesNotDuplicateCounters()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var items = new[] { new RecommendationExposureItemRequest("youtube", "vid-a", "shown") };
            var now = DateTime.UtcNow;

            await using (var db1 = CreateDbContext())
            {
                var first = await RecommendationService.RecordExposuresAsync(
                    db1, userId, RecommendationService.DailyMixShelfId, items, "batch-a", now);
                Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, first.Status);
            }

            await using (var db2 = CreateDbContext())
            {
                var retry = await RecommendationService.RecordExposuresAsync(
                    db2, userId, RecommendationService.DailyMixShelfId, items, "batch-a", now.AddMinutes(1));
                Assert.Equal(RecommendationService.ExposureBatchStatus.Duplicate, retry.Status);
            }

            await using var verify = CreateDbContext();
            var row = await verify.UserRecommendationExposures.SingleAsync(e => e.UserId == userId);
            Assert.Equal(1, row.ShownCount);
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // B. Mesmo usuário, mesmo batchId e payload diferente -> Conflict (409).
    [PostgresFact]
    public async Task ScenarioB_SameBatchIdDifferentPayloadReturnsConflict()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            await using (var db1 = CreateDbContext())
            {
                var first = await RecommendationService.RecordExposuresAsync(
                    db1, userId, RecommendationService.DailyMixShelfId,
                    [new RecommendationExposureItemRequest("youtube", "vid-1", "shown")],
                    "batch-b");
                Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, first.Status);
            }

            await using (var db2 = CreateDbContext())
            {
                var conflict = await RecommendationService.RecordExposuresAsync(
                    db2, userId, RecommendationService.DailyMixShelfId,
                    [new RecommendationExposureItemRequest("youtube", "vid-2", "shown")],
                    "batch-b");
                Assert.Equal(RecommendationService.ExposureBatchStatus.Conflict, conflict.Status);
            }
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // C. Dois requests concorrentes com mesmo batchId e payload -> apenas um aplica.
    [PostgresFact]
    public async Task ScenarioC_ConcurrentSameBatchIdAppliesExactlyOnce()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var items = new[] { new RecommendationExposureItemRequest("youtube", "vid-c", "shown") };

            var results = await RunConcurrentlyAsync(
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, items, "batch-c", ct: ct),
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, items, "batch-c", ct: ct));

            Assert.Equal(1, results.Count(r => r.Status == RecommendationService.ExposureBatchStatus.Processed));
            Assert.Equal(1, results.Count(r => r.Status == RecommendationService.ExposureBatchStatus.Duplicate));

            await using var verify = CreateDbContext();
            var row = await verify.UserRecommendationExposures.SingleAsync(e => e.UserId == userId);
            Assert.Equal(1, row.ShownCount);
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // D. Dois requests concorrentes com batchIds diferentes para a mesma faixa -> soma correta.
    [PostgresFact]
    public async Task ScenarioD_ConcurrentDifferentBatchIdsAccumulateShownCount()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var items = new[] { new RecommendationExposureItemRequest("youtube", "vid-d", "shown") };

            await RunConcurrentlyAsync(
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, items, "batch-d1", ct: ct),
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, items, "batch-d2", ct: ct));

            await using var verify = CreateDbContext();
            var row = await verify.UserRecommendationExposures.SingleAsync(e => e.UserId == userId);
            Assert.Equal(2, row.ShownCount);
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // E. Lote único com shown, clicked e played para a mesma faixa -> os três sinais preservados.
    [PostgresFact]
    public async Task ScenarioE_ShownClickedPlayedCoexistForSameTrack()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var now = DateTime.UtcNow;
            var items = new[]
            {
                new RecommendationExposureItemRequest("youtube", "vid-e", "shown"),
                new RecommendationExposureItemRequest("youtube", "vid-e", "clicked"),
                new RecommendationExposureItemRequest("youtube", "vid-e", "played")
            };

            await using (var db = CreateDbContext())
            {
                var res = await RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DiscoveryRadarShelfId, items, "batch-e", now);
                Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, res.Status);
            }

            await using var verify = CreateDbContext();
            var row = await verify.UserRecommendationExposures.SingleAsync(e => e.UserId == userId);
            Assert.Equal(1, row.ShownCount);
            Assert.NotNull(row.LastClickedAtUtc);
            Assert.NotNull(row.LastPlayedAtUtc);
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // F. Falha real durante o 2º upsert após inserir o batch -> rollback integral via RecordExposuresAsync.
    [PostgresFact]
    public async Task ScenarioF_RollbackLeavesNoOrphanBatchOrPartialExposure()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var items = new[]
            {
                new RecommendationExposureItemRequest("youtube", "vid-f1", "shown"),
                new RecommendationExposureItemRequest("youtube", "vid-f2", "shown")
            };

            var interceptor = new FailOnExposureUpsertInterceptor(failOnAttempt: 2);
            await using (var db = CreateDbContext(interceptor))
            {
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RecommendationService.RecordExposuresAsync(
                        db, userId, RecommendationService.DailyMixShelfId, items, "batch-f"));
                Assert.Contains("Falha simulada", ex.Message);
            }

            await using var verify = CreateDbContext();
            Assert.False(await verify.UserRecommendationExposureBatches.AnyAsync(b => b.UserId == userId && b.BatchId == "batch-f"));
            Assert.False(await verify.UserRecommendationExposures.AnyAsync(e => e.UserId == userId));
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // G. Dois usuários com mesmo batchId -> isolamento independente.
    [PostgresFact]
    public async Task ScenarioG_SameBatchIdAcrossUsersIsIsolated()
    {
        var (_, created) = await SeedUsersAsync(count: 2);
        var userA = created[0];
        var userB = created[1];
        try
        {
            var items = new[] { new RecommendationExposureItemRequest("youtube", "vid-g", "shown") };
            await using (var dbA = CreateDbContext())
            {
                var rA = await RecommendationService.RecordExposuresAsync(
                    dbA, userA, RecommendationService.DailyMixShelfId, items, "shared-batch");
                Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, rA.Status);
            }
            await using (var dbB = CreateDbContext())
            {
                var rB = await RecommendationService.RecordExposuresAsync(
                    dbB, userB, RecommendationService.DailyMixShelfId, items, "shared-batch");
                Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, rB.Status);
            }
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }

    // H. Múltiplas faixas em ordens opostas -> ordenação canônica evita deadlocks.
    [PostgresFact]
    public async Task ScenarioH_ConcurrentOppositeOrdersAvoidDeadlocks()
    {
        var (userId, created) = await SeedUsersAsync();
        try
        {
            var forward = new[]
            {
                new RecommendationExposureItemRequest("youtube", "vid-1", "shown"),
                new RecommendationExposureItemRequest("youtube", "vid-2", "shown"),
                new RecommendationExposureItemRequest("youtube", "vid-3", "shown")
            };
            var reverse = forward.Reverse().ToArray();

            var results = await RunConcurrentlyAsync(
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, forward, "batch-h1", ct: ct),
                (db, ct) => RecommendationService.RecordExposuresAsync(
                    db, userId, RecommendationService.DailyMixShelfId, reverse, "batch-h2", ct: ct));

            Assert.All(results, r => Assert.Equal(RecommendationService.ExposureBatchStatus.Processed, r.Status));

            await using var verify = CreateDbContext();
            var rows = await verify.UserRecommendationExposures
                .Where(e => e.UserId == userId)
                .ToListAsync();
            Assert.Equal(3, rows.Count);
            Assert.All(rows, r => Assert.Equal(2, r.ShownCount));
        }
        finally
        {
            await CleanupUsersAsync(created);
        }
    }
}
