using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Services;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Scheduling;

[Collection(nameof(ClinixDatabaseCollection))]
public class BookingRulesTests
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public BookingRulesTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableTheory]
    [InlineData(7, 40, "before opening")]
    [InlineData(17, 40, "after closing")]
    [InlineData(10, -1, "in the past")]
    public async Task Times_the_doctor_cannot_offer_are_refused(int hour, int daysAhead, string because)
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();

        var attempt = () => _clinic.BookAsync(patient, doctor, ClinicBuilder.At(hour, daysAhead: daysAhead));

        await attempt.Should().ThrowAsync<BusinessRuleException>(because);
        }

    [SkippableFact]
    public async Task A_deactivated_doctor_takes_no_new_bookings()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();

        using (var scope = _fixture.CreateScope())
            {
            var result = await scope.ServiceProvider.GetRequiredService<IUserManagementService>().DeleteUserAsync(doctor.UserId);
            result.IsSuccess.Should().BeTrue(result.Error);
            }

        var attempt = () => _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));
        await attempt.Should().ThrowAsync<BusinessRuleException>();
        }

    [SkippableFact]
    public async Task Offered_slots_leave_out_booked_ones()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        using var scope = _fixture.CreateScope(patient.Actor);
        var slots = await scope.ServiceProvider.GetRequiredService<IProviderAppService>().GetAvailableSlotsAsync(
            new AvailableSlotsRequest(doctor.RecordId, DateOnly.FromDateTime(ClinicBuilder.At(0).LocalDateTime)));

        slots.Should().HaveCount(15, "09:00 to 17:00 holds sixteen half-hours and one is taken");
        slots.Should().NotContain(s => s.Start == ClinicBuilder.At(10));
        }

    [SkippableFact]
    public async Task A_delay_moves_the_rest_of_the_day_and_spills_what_no_longer_fits()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patients = new[] { await _clinic.PatientAsync(), await _clinic.PatientAsync(), await _clinic.PatientAsync() };

        // The doctor's day ends at 17:00, so a 30 minute delay pushes the 16:30 out of it.
        var first = await _clinic.BookAsync(patients[0], doctor, ClinicBuilder.At(15, 30));
        var second = await _clinic.BookAsync(patients[1], doctor, ClinicBuilder.At(16));
        var last = await _clinic.BookAsync(patients[2], doctor, ClinicBuilder.At(16, 30));

        using (var scope = _fixture.CreateScope(doctor.Actor))
            (await scope.ServiceProvider.GetRequiredService<IDoctorActionsAppService>()
                .DelayCascadeAsync(first.Id, TimeSpan.FromMinutes(30))).Should().BeTrue();

        (await StartOfAsync(first.Id)).Should().Be(ClinicBuilder.At(16));
        (await StartOfAsync(second.Id)).Should().Be(ClinicBuilder.At(16, 30));
        (await StartOfAsync(last.Id)).Should().Be(ClinicBuilder.At(9, daysAhead: 41));
        }

    [SkippableFact]
    public async Task Completing_twice_creates_one_follow_up()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        async Task<bool> CompleteAsync()
            {
            using var scope = _fixture.CreateScope(doctor.Actor);
            return await scope.ServiceProvider.GetRequiredService<IAppointmentAppService>()
                .CompleteAsync(new CompleteAppointmentRequest(booked.Id));
            }

        (await CompleteAsync()).Should().BeTrue();
        (await CompleteAsync()).Should().BeFalse();

        using var check = _fixture.CreateScope();
        var db = check.ServiceProvider.GetRequiredService<ClinixDbContext>();
        (await db.FollowUps.CountAsync(f => f.AppointmentId == booked.Id)).Should().Be(1);
        (await db.Appointments.AsNoTracking().SingleAsync(a => a.Id == booked.Id)).Status.Should().Be(AppointmentStatus.Completed);
        }

    private async Task<DateTimeOffset> StartOfAsync(long appointmentId)
        {
        using var scope = _fixture.CreateScope();
        var appointment = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .Appointments.AsNoTracking().SingleAsync(a => a.Id == appointmentId);
        return appointment.When.Start;
        }
    }
