using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Events;
using FluentAssertions;

namespace Clinix.Tests.Unit.Domain;

/// <summary>
/// Pins the FollowUp lifecycle, including the reminder bookkeeping the
/// background reminder worker depends on.
/// </summary>
public class FollowUpTests
    {
    private static readonly DateTimeOffset Due = new(2026, 3, 5, 9, 0, 0, TimeSpan.Zero);

    private static FollowUp NewFollowUp() => FollowUp.Create(appointmentId: 42, dueBy: Due, reason: "post-op check");

    [Fact]
    public void A_new_follow_up_is_pending_and_unnotified()
        {
        var fu = NewFollowUp();

        fu.Status.Should().Be(FollowUpStatus.Pending);
        fu.AppointmentId.Should().Be(42);
        fu.DueBy.Should().Be(Due);
        fu.InitialNotificationSent.Should().BeFalse();
        fu.LastRemindedAt.Should().BeNull();
        fu.DomainEvents.Should().BeEmpty();
        }

    [Fact]
    public void RaiseCreatedEvent_is_rejected_before_the_follow_up_is_persisted()
        {
        var fu = NewFollowUp();

        var act = () => fu.RaiseCreatedEvent();

        act.Should().Throw<InvalidOperationException>();
        }

    [Fact]
    public void Complete_moves_a_pending_follow_up_to_completed()
        {
        var fu = NewFollowUp();

        fu.Complete("all clear");

        fu.Status.Should().Be(FollowUpStatus.Completed);
        fu.CompletedAt.Should().NotBeNull();
        fu.Notes.Should().Be("all clear");
        fu.DomainEvents.OfType<FollowUpCompleted>().Should().ContainSingle();
        }

    [Fact]
    public void Complete_is_ignored_once_the_follow_up_is_cancelled()
        {
        var fu = NewFollowUp();
        fu.Cancel();

        fu.Complete();

        fu.Status.Should().Be(FollowUpStatus.Cancelled);
        fu.DomainEvents.OfType<FollowUpCompleted>().Should().BeEmpty();
        }

    [Fact]
    public void Cancel_is_ignored_once_the_follow_up_is_completed()
        {
        var fu = NewFollowUp();
        fu.Complete();

        fu.Cancel();

        fu.Status.Should().Be(FollowUpStatus.Completed);
        }

    [Fact]
    public void Reschedule_only_applies_while_pending()
        {
        var pending = NewFollowUp();
        var completed = NewFollowUp();
        completed.Complete();
        var newDue = Due.AddDays(3);

        pending.Reschedule(newDue);
        completed.Reschedule(newDue);

        pending.DueBy.Should().Be(newDue);
        completed.DueBy.Should().Be(Due, "a completed follow-up must not move");
        }

    [Fact]
    public void RequestReminder_stamps_the_time_and_raises_the_event()
        {
        var fu = NewFollowUp();
        var now = DateTimeOffset.UtcNow;

        fu.RequestReminder(now).Should().BeTrue();

        fu.LastRemindedAt.Should().Be(now);
        fu.DomainEvents.OfType<FollowUpReminderDue>().Should().ContainSingle();
        }

    [Fact]
    public void Rescheduling_allows_a_new_reminder()
        {
        var fu = NewFollowUp();
        fu.RequestReminder(DateTimeOffset.UtcNow);

        fu.Reschedule(Due.AddDays(3));

        fu.LastRemindedAt.Should().BeNull();
        }

    [Fact]
    public void MarkInitialNotificationSent_is_recorded()
        {
        var fu = NewFollowUp();

        fu.MarkInitialNotificationSent();

        fu.InitialNotificationSent.Should().BeTrue();
        }
    }
