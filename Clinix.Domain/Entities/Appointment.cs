using Clinix.Domain.Exceptions;

namespace Clinix.Domain.Entities;
using Clinix.Domain.Abstractions;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Enums;
using Clinix.Domain.Events;
using Clinix.Domain.ValueObjects;

public sealed class Appointment : Entity
    {
    public long PatientId { get; private set; }
    public long ProviderId { get; private set; }

    public Patient? Patient { get; private set; }
    public Provider? Provider { get; private set; }
    public AppointmentType Type { get; private set; }
    public AppointmentStatus Status { get; private set; }
    public DateRange When { get; private set; } = null!;
    public string? Notes { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? UpdatedAt { get; private set; }

    /// <summary>When the front desk recorded that the patient had arrived.</summary>
    public DateTimeOffset? CheckedInAt { get; private set; }
    public List<FollowUp> FollowUps { get; private set; } = new();

    /// <summary>Optimistic concurrency token; EF throws DbUpdateConcurrencyException on a lost update.</summary>
    public byte[] RowVersion { get; private set; } = Array.Empty<byte>();

    private Appointment() { }

    private Appointment(long patientId, long providerId, AppointmentType type, DateRange when, string? notes)
        {
        PatientId = patientId;
        ProviderId = providerId;
        Type = type;
        When = when;
        Notes = notes;
        Status = AppointmentStatus.Scheduled;
        // ✅ Don't raise event here - will be raised after save when ID is assigned
        }

    public static Appointment Schedule(long patientId, long providerId, AppointmentType type, DateRange when, string? notes = null)
        => new Appointment(patientId, providerId, type, when, notes);

    // ✅ Method to raise event after save (called from application service)
    public void RaiseScheduledEvent()
        {
        if (Id == 0) throw new DomainRuleException("Cannot raise scheduled event before appointment is saved");
        Raise(new AppointmentScheduled(Id));
        }

    public void Reschedule(DateRange newWhen)
        {
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot reschedule an appointment that is {Describe(Status)}.");
        var prev = When.Start;
        When = newWhen;
        if (prev.LocalDateTime.Date != newWhen.Start.LocalDateTime.Date) CheckedInAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
        Raise(new AppointmentRescheduled(Id, prev, newWhen.Start));
        }

    public void Cancel(string? reason = null)
        {
        if (Status == AppointmentStatus.Cancelled) return;
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot cancel an appointment that is {Describe(Status)}.");

        Status = AppointmentStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
        Raise(new AppointmentCancelled(Id, reason));
        }

    /// <summary>
    /// Marks the visit as done. Returns false, changing nothing, when the
    /// appointment is not open, so callers do not act on a visit that never happened.
    /// </summary>
    public bool Complete()
        {
        if (!Status.BlocksSlot()) return false;

        Status = AppointmentStatus.Completed;
        UpdatedAt = DateTimeOffset.UtcNow;
        Raise(new AppointmentCompleted(Id));
        return true;
        }

    /// <summary>Records that the patient did not arrive. Only possible once the slot has started.</summary>
    public void MarkNoShow(DateTimeOffset now)
        {
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot mark an appointment that is {Describe(Status)} as a no-show.");
        if (now < When.Start)
            throw new DomainRuleException("An appointment cannot be a no-show before it starts.");

        Status = AppointmentStatus.NoShow;
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    /// <summary>Records that the patient has arrived. Only possible on the day itself.</summary>
    public void CheckIn(DateTimeOffset now)
        {
        if (CheckedInAt is not null) return;
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot check in for an appointment that is {Describe(Status)}.");
        if (now.LocalDateTime.Date != When.Start.LocalDateTime.Date)
            throw new DomainRuleException("Patients can only be checked in on the day of the appointment.");

        CheckedInAt = now;
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    /// <summary>Takes back a check-in made by mistake.</summary>
    public void UndoCheckIn()
        {
        if (CheckedInAt is null) return;
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot change the arrival of an appointment that is {Describe(Status)}.");
        CheckedInAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    public void Approve()
        {
        if (Status == AppointmentStatus.Confirmed) return;
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot approve an appointment that is {Describe(Status)}.");
        Status = AppointmentStatus.Confirmed;
        UpdatedAt = DateTimeOffset.UtcNow;
        Raise(new AppointmentApproved(Id));
        }

    public void Reject(string? reason = null)
        {
        if (!Status.BlocksSlot())
            throw new DomainRuleException($"Cannot reject an appointment that is {Describe(Status)}.");
        Status = AppointmentStatus.Rejected;
        UpdatedAt = DateTimeOffset.UtcNow;
        AddNote(string.IsNullOrWhiteSpace(reason) ? "Rejected." : $"Rejected: {reason}");
        Raise(new AppointmentRejected(Id, reason));
        }

    public void AddNote(string note)
        {
        if (string.IsNullOrWhiteSpace(note)) return;
        Notes = string.IsNullOrWhiteSpace(Notes) ? note.Trim() : $"{Notes}\n{note.Trim()}";
        UpdatedAt = DateTimeOffset.UtcNow;
        }

    private static string Describe(AppointmentStatus status)
        => status == AppointmentStatus.NoShow ? "a no-show" : status.ToString().ToLowerInvariant();

    public FollowUp CreateFollowUp(DateTimeOffset dueBy, string? reason = null)
        {
        var fu = FollowUp.Create(Id, dueBy, reason);
        FollowUps.Add(fu);
        return fu;
        }
    }
