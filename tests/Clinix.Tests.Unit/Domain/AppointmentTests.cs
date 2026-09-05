using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Events;
using Clinix.Domain.ValueObjects;
using FluentAssertions;

namespace Clinix.Tests.Unit.Domain;

/// <summary>
/// Pins the Appointment state machine: which transitions are legal from which
/// state, and which domain events each one raises.
/// </summary>
public class AppointmentTests
    {
    private static readonly DateTimeOffset Base = new(2026, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private static Appointment NewAppointment() =>
        Appointment.Schedule(
            patientId: 1,
            providerId: 2,
            type: AppointmentType.Consultation,
            when: new DateRange(Base, Base.AddHours(1)));

    [Fact]
    public void A_new_appointment_starts_scheduled_with_no_events()
        {
        var appt = NewAppointment();

        appt.Status.Should().Be(AppointmentStatus.Scheduled);
        appt.PatientId.Should().Be(1);
        appt.ProviderId.Should().Be(2);
        // The scheduled event is deliberately deferred until the row has an ID.
        appt.DomainEvents.Should().BeEmpty();
        }

    [Fact]
    public void RaiseScheduledEvent_is_rejected_before_the_appointment_is_persisted()
        {
        var appt = NewAppointment();

        var act = () => appt.RaiseScheduledEvent();

        act.Should().Throw<InvalidOperationException>();
        }

    [Fact]
    public void Cancel_moves_to_cancelled_and_raises_the_event()
        {
        var appt = NewAppointment();

        appt.Cancel("patient unwell");

        appt.Status.Should().Be(AppointmentStatus.Cancelled);
        appt.DomainEvents.OfType<AppointmentCancelled>().Should().ContainSingle();
        }

    [Fact]
    public void Cancelling_twice_is_idempotent()
        {
        var appt = NewAppointment();

        appt.Cancel();
        appt.Cancel();

        appt.Status.Should().Be(AppointmentStatus.Cancelled);
        appt.DomainEvents.OfType<AppointmentCancelled>().Should().ContainSingle();
        }

    [Fact]
    public void Complete_moves_a_scheduled_appointment_to_completed()
        {
        var appt = NewAppointment();

        appt.Complete();

        appt.Status.Should().Be(AppointmentStatus.Completed);
        appt.DomainEvents.OfType<AppointmentCompleted>().Should().ContainSingle();
        }

    [Fact]
    public void Complete_is_ignored_once_the_appointment_is_cancelled()
        {
        var appt = NewAppointment();
        appt.Cancel();

        appt.Complete();

        appt.Status.Should().Be(AppointmentStatus.Cancelled);
        appt.DomainEvents.OfType<AppointmentCompleted>().Should().BeEmpty();
        }

    [Fact]
    public void Approve_moves_to_confirmed()
        {
        var appt = NewAppointment();

        appt.Approve();

        appt.Status.Should().Be(AppointmentStatus.Confirmed);
        appt.DomainEvents.OfType<AppointmentApproved>().Should().ContainSingle();
        }

    [Fact]
    public void Approve_is_rejected_from_a_terminal_state()
        {
        var appt = NewAppointment();
        appt.Cancel();

        var act = () => appt.Approve();

        act.Should().Throw<InvalidOperationException>();
        }

    [Fact]
    public void Reject_is_rejected_once_the_appointment_is_completed()
        {
        var appt = NewAppointment();
        appt.Complete();

        var act = () => appt.Reject("too late");

        act.Should().Throw<InvalidOperationException>();
        }

    [Fact]
    public void Reject_records_the_reason_in_the_notes()
        {
        var appt = NewAppointment();

        appt.Reject("provider unavailable");

        appt.Status.Should().Be(AppointmentStatus.Rejected);
        appt.Notes.Should().Contain("provider unavailable");
        }

    [Fact]
    public void Reschedule_moves_the_window_and_raises_the_event()
        {
        var appt = NewAppointment();
        var newWindow = new DateRange(Base.AddDays(1), Base.AddDays(1).AddHours(1));

        appt.Reschedule(newWindow);

        appt.When.Start.Should().Be(newWindow.Start);
        appt.DomainEvents.OfType<AppointmentRescheduled>().Should().ContainSingle();
        }

    [Fact]
    public void Reschedule_is_rejected_from_a_terminal_state()
        {
        var appt = NewAppointment();
        appt.Cancel();

        var act = () => appt.Reschedule(new DateRange(Base.AddDays(1), Base.AddDays(1).AddHours(1)));

        act.Should().Throw<InvalidOperationException>();
        }

    [Fact]
    public void AddNote_appends_rather_than_overwriting()
        {
        var appt = NewAppointment();

        appt.AddNote("first");
        appt.AddNote("second");

        appt.Notes.Should().Contain("first").And.Contain("second");
        }

    [Fact]
    public void AddNote_ignores_blank_input()
        {
        var appt = NewAppointment();

        appt.AddNote("   ");

        appt.Notes.Should().BeNullOrEmpty();
        }

    [Fact]
    public void ClearDomainEvents_empties_the_queue()
        {
        var appt = NewAppointment();
        appt.Cancel();

        appt.ClearDomainEvents();

        appt.DomainEvents.Should().BeEmpty();
        }
    }
