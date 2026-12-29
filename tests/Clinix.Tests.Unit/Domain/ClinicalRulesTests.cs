using Clinix.Domain.Entities;
using Clinix.Domain.Entities.Clinical;
using Clinix.Domain.Enums;
using Clinix.Domain.Exceptions;
using Clinix.Domain.ValueObjects;
using FluentAssertions;

namespace Clinix.Tests.Unit.Domain;

public class ClinicalRulesTests
    {
    private static readonly DateTimeOffset Now = new(2026, 3, 2, 10, 0, 0, TimeSpan.Zero);

    private static Appointment NewAppointment()
        => Appointment.Schedule(1, 2, AppointmentType.Consultation, new DateRange(Now, Now.AddMinutes(30)));

    private static VisitRecord NewRecord(bool isDraft = false)
        {
        var record = VisitRecord.For(NewAppointment(), Now);
        record.Write("Migraine", null, null, VitalSigns.None, Now, isDraft);
        return record;
        }

    [Theory]
    [InlineData(50.0, null, null, null)]
    [InlineData(null, 120, null, null)]
    [InlineData(null, 80, 120, null)]
    [InlineData(null, null, null, 5)]
    public void Impossible_measurements_are_refused(double? temperature, int? systolic, int? diastolic, int? pulse)
        {
        var act = () => VitalSigns.Create((decimal?)temperature, systolic, diastolic, pulse, null);
        act.Should().Throw<DomainRuleException>();
        }

    [Fact]
    public void A_completed_record_locks_after_a_day_and_a_draft_does_not()
        {
        var record = NewRecord();
        record.IsEditable(Now.AddHours(23), isDraft: false).Should().BeTrue();
        record.IsEditable(Now.AddHours(24), isDraft: false).Should().BeFalse();

        var draft = NewRecord(isDraft: true);
        draft.Write("Cluster headache", null, null, VitalSigns.None, Now.AddDays(3), isDraft: true);
        draft.CreatedAt.Should().Be(Now.AddDays(3), "the day to edit starts when the visit is completed");
        }

    [Fact]
    public void Corrections_are_added_below_the_record()
        {
        var record = NewRecord();
        record.AddCorrection("First", "Dr A", Now.AddDays(2));
        record.AddCorrection("Second", "Dr A", Now.AddDays(3));

        record.Diagnosis.Should().Be("Migraine");
        record.Addenda!.Split('\n').Should().HaveCount(2).And.SatisfyRespectively(
            first => first.Should().EndWith("(Dr A): First"), second => second.Should().EndWith("(Dr A): Second"));
        }

    [Fact]
    public void The_pharmacy_hands_out_at_most_what_was_prescribed()
        {
        var item = PrescriptionItem.Create("Paracetamol", "1 a day", 10, 5, null);
        item.Dispense(4, "Chemist", Now);
        item.Remaining.Should().Be(6);

        var tooMuch = () => item.Dispense(7, "Chemist", Now);
        tooMuch.Should().Throw<DomainRuleException>();

        item.Close("Chemist");
        item.Remaining.Should().Be(0);
        var closed = () => item.Dispense(1, "Chemist", Now);
        closed.Should().Throw<DomainRuleException>();
        }

    [Fact]
    public void A_prescription_cannot_change_once_the_pharmacy_has_handled_it()
        {
        var record = NewRecord();
        var item = PrescriptionItem.Create("Paracetamol", "1 a day", 10, 5, null);
        record.Prescribe([item]);
        item.Dispense(1, "Chemist", Now);

        var act = () => record.Prescribe([]);
        act.Should().Throw<DomainRuleException>();
        }

    [Fact]
    public void Moving_an_appointment_to_another_day_clears_the_arrival()
        {
        var appointment = NewAppointment();
        appointment.CheckIn(Now);
        appointment.Reschedule(new DateRange(Now.AddDays(1), Now.AddDays(1).AddMinutes(30)));
        appointment.CheckedInAt.Should().BeNull();
        }

    [Fact]
    public void Time_off_covers_both_ends()
        {
        var today = new DateOnly(2026, 3, 2);
        var timeOff = ProviderTimeOff.Create(1, today, today.AddDays(2), null, today);

        timeOff.Covers(today).Should().BeTrue();
        timeOff.Covers(today.AddDays(2)).Should().BeTrue();
        timeOff.Covers(today.AddDays(3)).Should().BeFalse();

        var backwards = () => ProviderTimeOff.Create(1, today.AddDays(1), today, null, today);
        backwards.Should().Throw<DomainRuleException>();
        }
    }
