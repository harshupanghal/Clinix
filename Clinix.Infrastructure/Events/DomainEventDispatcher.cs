using System.Text.Json;
using Clinix.Domain.Abstractions;
using Clinix.Domain.Entities;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Events;

/// <summary>
/// Turns domain events raised on tracked entities into OutboxMessage rows.
/// Deliberately does not call SaveChanges - the caller's SaveChanges persists
/// the business rows and these outbox rows together.
/// </summary>
public sealed class DomainEventDispatcher
    {
    private readonly ClinixDbContext _db;

    public DomainEventDispatcher(ClinixDbContext db) => _db = db;

    /// <summary>Suppresses event capture while demo data is being seeded.</summary>
    public static bool IsSeeding { get; set; }

    public void DispatchEvents()
        {
        if (IsSeeding) return;

        var entities = _db.ChangeTracker.Entries<Entity>()
            .Where(e => e.Entity.DomainEvents.Count > 0)
            .Select(e => e.Entity)
            .ToList();

        if (entities.Count == 0) return;

        foreach (var entity in entities)
            {
            foreach (var evt in entity.DomainEvents)
                {
                _db.OutboxMessages.Add(new OutboxMessage
                    {
                    Type = evt.GetType().Name,
                    PayloadJson = JsonSerializer.Serialize(evt, evt.GetType()),
                    OccurredAtUtc = DateTime.UtcNow,
                    Processed = false,
                    Channel = "Notification"
                    });
                }

            entity.ClearDomainEvents();
            }
        }
    }
