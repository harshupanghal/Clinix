namespace Clinix.Application.Interfaces.Functionalities;

using System.Data;

/// <summary>
/// The single commit boundary for the application.
///
/// Repositories only stage changes on the tracked graph; nothing is persisted
/// until this unit of work is committed. That is what lets a business write and
/// the outbox row it produces land in the same database transaction.
/// </summary>
public interface IUnitOfWork
    {
    Task BeginTransactionAsync(CancellationToken ct = default);

    Task BeginTransactionAsync(IsolationLevel isolationLevel, CancellationToken ct = default);

    Task CommitAsync(CancellationToken ct = default);

    Task RollbackAsync(CancellationToken ct = default);

    Task SaveChangesAsync(CancellationToken ct = default);

    /// <summary>
    /// Runs <paramref name="operation"/> inside a transaction at the requested
    /// isolation level, retrying the whole unit on transient faults and
    /// deadlocks. The operation must be idempotent, because it can run more
    /// than once.
    /// </summary>
    Task<T> ExecuteInTransactionAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        IsolationLevel isolationLevel = IsolationLevel.ReadCommitted,
        CancellationToken ct = default);
    }
