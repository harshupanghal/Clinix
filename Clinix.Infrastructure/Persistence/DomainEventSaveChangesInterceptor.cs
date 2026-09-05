using Clinix.Infrastructure.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Clinix.Infrastructure.Persistence;

/// <summary>
/// Drains domain events off tracked entities into the outbox table just before
/// SaveChanges writes, so the outbox row is part of the same transaction as the
/// business change that produced it.
/// </summary>
public sealed class DomainEventSaveChangesInterceptor : SaveChangesInterceptor
    {
    // AsyncLocal, not ThreadStatic: an async SaveChanges can resume on a
    // different thread-pool thread, which would leak or lose a ThreadStatic
    // guard and let the dispatcher re-enter.
    private static readonly AsyncLocal<bool> IsProcessingEvents = new();

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result)
        {
        DispatchEventsIfNeeded(eventData.Context);
        return base.SavingChanges(eventData, result);
        }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken ct = default)
        {
        DispatchEventsIfNeeded(eventData.Context);
        return await base.SavingChangesAsync(eventData, result, ct);
        }

    private static void DispatchEventsIfNeeded(DbContext? context)
        {
        if (IsProcessingEvents.Value) return;
        if (context is not ClinixDbContext clinixContext) return;

        try
            {
            IsProcessingEvents.Value = true;
            new DomainEventDispatcher(clinixContext).DispatchEvents();
            }
        finally
            {
            IsProcessingEvents.Value = false;
            }
        }
    }
