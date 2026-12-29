using System.Data;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Data;

/// <summary>
/// Owns every commit in the application.
///
/// There is no public Begin/Commit pair on purpose: with connection retries on,
/// EF Core only allows a transaction it can replay from the start, and
/// <see cref="ExecuteInTransactionAsync"/> is the one shape that guarantees it.
/// </summary>
public class UnitOfWork : IUnitOfWork
    {
    private readonly ClinixDbContext _dbContext;

    public UnitOfWork(ClinixDbContext dbContext) => _dbContext = dbContext;

    public async Task SaveChangesAsync(CancellationToken ct = default)
        {
        try
            {
            await _dbContext.SaveChangesAsync(ct);
            }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
            {
            throw new UniqueConstraintException(ex);
            }
        }

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken ct = default)
        {
        // The execution strategy owns the retry loop. Everything inside it -
        // including BeginTransaction - must be replayable, so the whole unit is
        // created and disposed within the delegate.
        var strategy = _dbContext.Database.CreateExecutionStrategy();

        try
            {
            return await strategy.ExecuteAsync(async () =>
            {
                // Start from what the database says now. Under Blazor Server this
                // context lives as long as the browser tab, so anything already
                // tracked may be hours old.
                _dbContext.ChangeTracker.Clear();

                await using var transaction =
                    await _dbContext.Database.BeginTransactionAsync(isolationLevel, ct);

                var result = await operation(ct);
                await SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);

                return result;
            });
            }
        finally
            {
            // Leave nothing behind: after a failure the tracked graph no longer
            // matches the rolled-back database, and would poison the next save.
            _dbContext.ChangeTracker.Clear();
            }
        }

    // 2601: duplicate key in a unique index. 2627: unique constraint violation.
    private static bool IsUniqueViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 };
    }
