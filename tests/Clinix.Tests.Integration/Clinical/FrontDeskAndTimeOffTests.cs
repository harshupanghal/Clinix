using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Exceptions;
using Clinix.Domain.ValueObjects;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Clinical;

[Collection(nameof(ClinixDatabaseCollection))]
public class FrontDeskAndTimeOffTests
    {
    private static readonly DateOnly Day = DateOnly.FromDateTime(ClinicBuilder.At(0).LocalDateTime);

    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public FrontDeskAndTimeOffTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task Reception_registers_finds_and_books_a_walk_in()
        {
        _fixture.SkipUnlessAvailable();
        var desk = (await _clinic.StaffAsync(Roles.Receptionist)).Actor;
        var doctor = await _clinic.DoctorAsync();
        var phone = ClinicBuilder.NextPhone();

        var registered = await _fixture.AsAsync(desk, (IFrontDeskService s) =>
            s.RegisterPatientAsync(new("Asha Walkin", phone, null, new DateTime(1990, 1, 2), "Female")));
        registered.IsSuccess.Should().BeTrue(registered.Error);

        (await _fixture.AsAsync(desk, (IFrontDeskService s) => s.RegisterPatientAsync(new("Someone Else", phone, null, null, null))))
            .IsSuccess.Should().BeFalse("the phone number is taken");

        var found = await _fixture.AsAsync(desk, (IFrontDeskService s) => s.SearchPatientsAsync(phone[..9]));
        found.Should().Contain(p => p.PatientId == registered.Value && p.Name == "Asha Walkin");
        (await _fixture.AsAsync(desk, (IFrontDeskService s) => s.SearchPatientsAsync("as"))).Should().BeEmpty("two letters would list too many people");

        var booked = await _fixture.AsAsync(desk, (IAppointmentAppService s) => s.ScheduleAsync(new(
            registered.Value, doctor.RecordId, AppointmentType.Consultation, ClinicBuilder.At(9), ClinicBuilder.At(9, 30), null)));
        (await _fixture.AsAsync(desk, (IFrontDeskService s) => s.GetDayAsync(Day))).Should().Contain(r => r.AppointmentId == booked.Id);
        await _fixture.AsAsync(desk, (IAppointmentAppService s) => s.CancelAsync(new(booked.Id, "Called off")));
        }

    [SkippableFact]
    public async Task Front_desk_functions_are_closed_to_everyone_else()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        var other = await _clinic.PatientAsync();

        foreach (var actor in new[] { patient.Actor, (await _clinic.DoctorAsync()).Actor, (await _clinic.StaffAsync(Roles.Chemist)).Actor })
            {
            Func<IFrontDeskService, Task>[] calls =
                [
                s => s.GetDayAsync(Day), s => s.SearchPatientsAsync("Patient"), s => s.GetPatientAsync(other.RecordId),
                s => s.CheckInAsync(1), s => s.UndoCheckInAsync(1), s => s.RegisterPatientAsync(new("X Y", ClinicBuilder.NextPhone(), null, null, null))
                ];
            foreach (var call in calls)
                await FluentActions.Awaiting(() => _fixture.AsAsync(actor, call)).Should().ThrowAsync<ForbiddenException>();
            }
        }

    [SkippableFact]
    public async Task Patients_check_in_on_the_day_only()
        {
        _fixture.SkipUnlessAvailable();
        var desk = (await _clinic.StaffAsync(Roles.Receptionist)).Actor;
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var later = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));
        var today = await InsertTodayAsync(patient, doctor);

        await FluentActions.Awaiting(() => _fixture.AsAsync(desk, (IFrontDeskService s) => s.CheckInAsync(later.Id)))
            .Should().ThrowAsync<DomainRuleException>();

        await _fixture.AsAsync(desk, (IFrontDeskService s) => s.CheckInAsync(today));
        (await ArrivalAsync(today)).Should().NotBeNull();
        await _fixture.AsAsync(desk, (IFrontDeskService s) => s.UndoCheckInAsync(today));
        (await ArrivalAsync(today)).Should().BeNull();
        }

    [SkippableFact]
    public async Task Time_off_closes_the_calendar_until_it_is_removed()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();

        (await AddTimeOffAsync(doctor)).Should().Be(new TimeOffResult(true, 0));

        (await SlotsAsync(patient, doctor)).Should().BeEmpty();
        await FluentActions.Awaiting(() => _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10))).Should().ThrowAsync<BusinessRuleException>();
        await FluentActions.Awaiting(() => AddTimeOffAsync(doctor)).Should().ThrowAsync<BusinessRuleException>("the days overlap");

        var id = (await _fixture.AsAsync(doctor.Actor, (ITimeOffAppService s) => s.GetAsync(doctor.RecordId))).Single().Id;
        await FluentActions.Awaiting(async () => await _fixture.AsAsync((await _clinic.DoctorAsync()).Actor, (ITimeOffAppService s) => s.RemoveAsync(id)))
            .Should().ThrowAsync<ForbiddenException>();
        await _fixture.AsAsync(doctor.Actor, (ITimeOffAppService s) => s.RemoveAsync(id));
        (await SlotsAsync(patient, doctor)).Should().HaveCount(16);
        }

    [SkippableFact]
    public async Task Booked_patients_are_cancelled_only_when_the_doctor_agrees_and_never_told_why()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        (await AddTimeOffAsync(doctor)).Should().Be(new TimeOffResult(false, 1));
        (await StatusAsync(booked.Id)).Should().NotBe(AppointmentStatus.Cancelled);

        (await AddTimeOffAsync(doctor, cancel: true)).Should().Be(new TimeOffResult(true, 1));
        (await StatusAsync(booked.Id)).Should().Be(AppointmentStatus.Cancelled);

        using var scope = _fixture.CreateScope();
        var messages = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().OutboxMessages.AsNoTracking().ToListAsync();
        messages.Should().Contain(m => m.Type.Contains("Cancelled") && m.PayloadJson.Contains($"{booked.Id}"));
        messages.Should().NotContain(m => m.PayloadJson.Contains("Private reason"));
        }

    [SkippableFact]
    public async Task Booking_and_time_off_at_the_same_moment_never_both_succeed()
        {
        _fixture.SkipUnlessAvailable();

        for (var round = 0; round < 5; round++)
            {
            var doctor = await _clinic.DoctorAsync();
            var patients = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => _clinic.PatientAsync()));

            var timeOff = Task.Run(() => AddTimeOffAsync(doctor));
            var bookings = patients.Select((p, i) => Task.Run(async () =>
                await Record.ExceptionAsync(() => _clinic.BookAsync(p, doctor, ClinicBuilder.At(9 + i))) is null)).ToList();

            var added = (await timeOff).Added;
            var booked = (await Task.WhenAll(bookings)).Count(ok => ok);

            (added && booked > 0).Should().BeFalse($"round {round}: {booked} patients would come to a closed clinic");
            }
        }

    private Task<TimeOffResult> AddTimeOffAsync(ClinicBuilder.Person doctor, bool cancel = false)
        => _fixture.AsAsync(doctor.Actor, (ITimeOffAppService s) => s.AddAsync(new(doctor.RecordId, Day, Day, "Private reason", cancel)));

    private async Task<List<(DateTimeOffset Start, DateTimeOffset End)>> SlotsAsync(ClinicBuilder.Person patient, ClinicBuilder.Person doctor)
        => (await _fixture.AsAsync(patient.Actor, (IProviderAppService s) => s.GetAvailableSlotsAsync(new(doctor.RecordId, Day)))).ToList();

    private async Task<long> InsertTodayAsync(ClinicBuilder.Person patient, ClinicBuilder.Person doctor)
        {
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
        return (await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().ExecuteInTransactionAsync(_ =>
        {
            var now = DateTimeOffset.Now;
            var appointment = Appointment.Schedule(
                patient.RecordId, doctor.RecordId, AppointmentType.Consultation, new DateRange(now, now.AddMinutes(30)));
            db.Appointments.Add(appointment);
            return Task.FromResult(appointment);
        })).Id;
        }

    private async Task<DateTimeOffset?> ArrivalAsync(long id)
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Appointments.Where(a => a.Id == id).Select(a => a.CheckedInAt).SingleAsync();
        }

    private async Task<AppointmentStatus> StatusAsync(long id)
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Appointments.Where(a => a.Id == id).Select(a => a.Status).SingleAsync();
        }
    }
