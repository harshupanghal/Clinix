using Clinix.Domain.Exceptions;

namespace Clinix.Domain.Entities;
using Clinix.Domain.Abstractions;
using Clinix.Domain.Enums;
using Clinix.Domain.Events;

public sealed class FollowUp : Entity
    {
    public long AppointmentId { get; private set; }
    public DateTimeOffset DueBy { get; private set; }
    public FollowUpStatus Status { get; private set; }
    public string? Reason { get; private set; }
    public string? Notes { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; private set; }
    public DateTimeOffset? UpdatedAt { get; private set; }
    public DateTimeOffset? LastRemindedAt { get; private set; }

    // ✅ NEW: Track if initial notification was sent
    public bool InitialNotificationSent { get; private set; } = false;

    /// <summary>Optimistic concurrency token; EF throws DbUpdateConcurrencyException on a lost update.</summary>
    public byte[] RowVersion { get; private set; } = Array.Empty<byte>();

    private FollowUp() { }

    private FollowUp(long appointmentId, DateTimeOffset dueBy, string? reason)
        {
        AppointmentId = appointmentId;
        DueBy = dueBy;
        Reason = reason;
        Status = FollowUpStatus.Pending;
        // ✅ Don't raise event here - will be raised after save
        }

    public static FollowUp Create(long appointmentId, DateTimeOffset dueBy, string? reason = null)
        => new FollowUp(appointmentId, dueBy, reason);

    // ✅ Method to raise event after save
    public void RaiseCreatedEvent()
        {
        if (Id == 0) throw new DomainRuleException("Cannot raise created event before follow-up is saved");
        Raise(new FollowUpCreated(Id, AppointmentId));
        }

    // ✅ Mark as notified to prevent duplicate initial notifications
    public void MarkInitialNotificationSent()
        {
        InitialNotificationSent = true;
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    public void Reschedule(DateTimeOffset newDueBy)
        {
        if (Status != FollowUpStatus.Pending) return;
        DueBy = newDueBy;
        LastRemindedAt = null; // a new due date earns a new reminder
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    public void Complete(string? notes = null)
        {
        if (Status != FollowUpStatus.Pending) return;
        Status = FollowUpStatus.Completed;
        CompletedAt = DateTimeOffset.UtcNow;
        Notes = notes ?? Notes;
        Raise(new FollowUpCompleted(Id));
        }

    public void Cancel(string? notes = null)
        {
        if (Status == FollowUpStatus.Completed) return;
        Status = FollowUpStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
        Notes = notes ?? Notes;
        }

    /// <summary>
    /// Queues the one reminder this due date gets. The timestamp and the event
    /// commit together, and RowVersion lets only one scanner win, so running
    /// several instances cannot send the reminder twice.
    /// </summary>
    public bool RequestReminder(DateTimeOffset now)
        {
        if (Status != FollowUpStatus.Pending || LastRemindedAt is not null) return false;

        LastRemindedAt = now;
        Raise(new FollowUpReminderDue(Id));
        return true;
        }
    }
