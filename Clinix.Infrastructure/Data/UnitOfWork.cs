using System.Data;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Clinix.Infrastructure.Data;

public class UnitOfWork : IUnitOfWork
    {
    private readonly ClinixDbContext _dbContext;
    private IDbContextTransaction? _transaction;

    public UnitOfWork(ClinixDbContext dbContext) => _dbContext = dbContext;

    public Task BeginTransactionAsync(CancellationToken ct = default)
        => BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

    public async Task BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken ct = default)
        {
        if (_transaction != null) return;
        _transaction = await _dbContext.Database.BeginTransactionAsync(isolationLevel, ct);
        }

    public async Task CommitAsync(CancellationToken ct = default)
        {
        if (_transaction == null)
            {
            await _dbContext.SaveChangesAsync(ct);
            return;
            }

        await _dbContext.SaveChangesAsync(ct);
        await _transaction.CommitAsync(ct);
        await _transaction.DisposeAsync();
        _transaction = null;
        }

    public async Task RollbackAsync(CancellationToken ct = default)
        {
        if (_transaction == null) return;
        await _transaction.RollbackAsync(ct);
        await _transaction.DisposeAsync();
        _transaction = null;
        }

    public Task SaveChangesAsync(CancellationToken ct = default)
        => _dbContext.SaveChangesAsync(ct);

    public async Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken ct = default)
        {
        // The execution strategy owns the retry loop. Everything inside it -
        // including BeginTransaction - must be replayable, so the whole unit is
        // created and disposed within the delegate.
        var strategy = _dbContext.Database.CreateExecutionStrategy();

        return await strategy.ExecuteAsync(async () =>
        {
            // A retry replays the delegate, so drop any entity state left over
            // from a failed attempt before starting again.
            _dbContext.ChangeTracker.Clear();

            await using var transaction =
                await _dbContext.Database.BeginTransactionAsync(isolationLevel, ct);

            _transaction = transaction;
            try
                {
                var result = await operation(ct);
                await _dbContext.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return result;
                }
            finally
                {
                _transaction = null;
                }
        });
        }
    }
