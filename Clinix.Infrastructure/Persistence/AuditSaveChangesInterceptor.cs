using System.Text.RegularExpressions;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Entities.Clinical;
using Clinix.Infrastructure.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Infrastructure.Persistence;

/// <summary>
/// Writes an audit entry for every change to patient data and accounts, whoever
/// makes it. It sits on the save itself, so a new feature cannot forget to log.
///
/// The entries go through the same connection and transaction as the change:
/// if one is rolled back, so is the other.
/// </summary>
public sealed partial class AuditSaveChangesInterceptor : SaveChangesInterceptor
    {
    private const int MaxDetails = 500;

    // Bookkeeping that changes along with something else, or on every sign-in.
    private static readonly HashSet<string> Ignored =
        ["UpdatedAt", "UpdatedBy", "CreatedAt", "CreatedBy", "RowVersion", "SecurityStamp", "FailedLoginCount",
         "LockoutEndUtc", "LastRemindedAt", "InitialNotificationSent", "LastDispensedAt", "DispensedBy"];

    // The only fields whose values are written down. None of them says anything about someone's health.
    private static readonly HashSet<string> ShowValues = ["Status", "IsDeleted", "DispensedQuantity", "IsClosed"];

    private readonly IServiceProvider _services;
    private readonly List<(EntityEntry Entry, string Action, string? Details)> _pending = [];

    private (long? Id, string Name, string Role) _actor;

    public AuditSaveChangesInterceptor(IServiceProvider services) => _services = services;

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
        Collect(eventData.Context);
        if (_pending.Count == 0) return result;

        _pending.Clear();
        throw new InvalidOperationException("Use SaveChangesAsync. Changes to patient data are logged asynchronously.");
        }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
        Collect(eventData.Context);

        if (_pending.Count > 0 && eventData.Context!.Database.CurrentTransaction is null)
            {
            _pending.Clear();
            throw new InvalidOperationException("Change patient data inside IUnitOfWork.ExecuteInTransactionAsync, so its audit entry cannot get lost.");
            }

        // Before the save: looking someone up uses a second connection, which
        // would wait forever on a row this transaction has just locked.
        if (_pending.Count > 0) _actor = await FindActorAsync(ct);
        return result;
        }

    // After the save, because only then do new rows have their ids.
    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
        if (_pending.Count == 0 || eventData.Context is not ClinixDbContext db) return result;

        var changes = _pending.ToList();
        _pending.Clear();

        var actor = _actor;
        var now = DateTime.UtcNow;

        db.AuditEntries.AddRange(changes.Select(c => new AuditEntry
            {
            AtUtc = now,
            ActorUserId = actor.Id,
            ActorName = actor.Name,
            ActorRole = actor.Role,
            Action = c.Action,
            Subject = SubjectOf(c.Entry.Entity)!,
            SubjectId = IdOf(c.Entry),
            PatientId = PatientOf(c.Entry.Entity, db),
            Details = c.Details
            }));
        await db.SaveChangesAsync(ct);

        return result;
        }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken ct = default)
        {
        _pending.Clear();
        return Task.CompletedTask;
        }

    private void Collect(DbContext? context)
        {
        if (context is not ClinixDbContext db || DomainEventDispatcher.IsSeeding) return;
        _pending.Clear();

        foreach (var entry in db.ChangeTracker.Entries().ToList())
            {
            if (SubjectOf(entry.Entity) is null) continue;

            switch (entry.State)
                {
                case EntityState.Added:
                    _pending.Add((entry, AuditEntry.Created, null));
                    break;
                case EntityState.Deleted:
                    _pending.Add((entry, AuditEntry.Deleted, null));
                    break;
                case EntityState.Modified or EntityState.Unchanged when Describe(entry) is { } details:
                    _pending.Add((entry, AuditEntry.Changed, details));
                    break;
                }
            }
        }

    private static string? SubjectOf(object entity) => entity switch
        {
        Appointment => "Appointment",
        FollowUp => "Follow-up",
        VisitRecord => "Visit record",
        PrescriptionItem => "Prescribed medicine",
        Patient => "Patient profile",
        User => "Account",
        ProviderTimeOff => "Time off",
        _ => null
        };

    private static long? PatientOf(object entity, ClinixDbContext db) => entity switch
        {
        Appointment a => a.PatientId,
        VisitRecord v => v.PatientId,
        Patient p => p.PatientId,
        PrescriptionItem i => i.VisitRecord?.PatientId ?? db.VisitRecords.Local.FirstOrDefault(v => v.Id == i.VisitRecordId)?.PatientId,
        FollowUp f => db.Appointments.Local.FirstOrDefault(a => a.Id == f.AppointmentId)?.PatientId,
        _ => null
        };

    private static long IdOf(EntityEntry entry)
        => Convert.ToInt64(entry.Property(entry.Metadata.FindPrimaryKey()!.Properties[0].Name).CurrentValue);

    /// <summary>The fields that changed, or null when only bookkeeping did.</summary>
    private static string? Describe(EntityEntry entry)
        {
        var fields = entry.Properties
            .Where(p => p.IsModified && !Ignored.Contains(p.Metadata.Name) && !Equals(p.OriginalValue, p.CurrentValue))
            .Select(p => ShowValues.Contains(p.Metadata.Name)
                ? $"{Readable(p.Metadata.Name)}: {p.OriginalValue} to {p.CurrentValue}"
                : Readable(p.Metadata.Name))
            .ToList();

        // Value objects, such as an appointment's time, are tracked separately from their owner.
        fields.AddRange(entry.References
            .Where(r => r.TargetEntry is { } target && target.Metadata.IsOwned() && HasChanged(target))
            .Select(r => r.Metadata.Name == nameof(Appointment.When) ? "Time" : Readable(r.Metadata.Name)));

        if (fields.Count == 0) return null;

        var text = string.Join(", ", fields);
        return text.Length <= MaxDetails ? text : text[..MaxDetails];
        }

    private static bool HasChanged(EntityEntry owned)
        => owned.State == EntityState.Added
           || (owned.State == EntityState.Modified
               && owned.Properties.Any(p => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue)));

    private static string Readable(string name) => name switch
        {
        nameof(User.PasswordHash) => "Password",
        nameof(User.IsDeleted) => "Deactivated",
        _ => Capital().Replace(name, " $1").TrimStart()
        };

    private async Task<(long? Id, string Name, string Role)> FindActorAsync(CancellationToken ct)
        {
        try
            {
            return await _services.GetRequiredService<IActorProvider>().GetAsync(ct) is { } actor
                ? (actor.UserId, actor.Name, actor.Roles.LastOrDefault() ?? "")
                : (null, "Not signed in", "");
            }
        catch (InvalidOperationException)
            {
            // Background workers have no sign-in state at all.
            return (null, "System", "");
            }
        }

    [GeneratedRegex("(?<=[a-z])([A-Z])")]
    private static partial Regex Capital();
    }
