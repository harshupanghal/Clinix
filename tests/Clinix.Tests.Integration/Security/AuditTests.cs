using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Security;

[Collection(nameof(ClinixDatabaseCollection))]
public class AuditTests
    {
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Today);

    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public AuditTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task Reading_a_record_is_logged_once_and_never_for_ones_own()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var visited = await _clinic.CompletedVisitAsync(patient, doctor);

        for (var i = 0; i < 3; i++)
            {
            await _fixture.AsAsync(doctor.Actor, (IVisitService s) => s.GetAsync(visited));
            await _fixture.AsAsync(patient.Actor, (IVisitService s) => s.GetAsync(visited));
            }

        var views = (await EntriesAsync(patient)).Where(e => e.Action == AuditEntry.Viewed && e.Subject == "Visit record");
        views.Should().ContainSingle().Which.ActorUserId.Should().Be(doctor.UserId);
        }

    [SkippableFact]
    public async Task Changes_are_logged_with_who_and_which_fields_but_without_medical_details()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        await _fixture.AsAsync(patient.Actor, (IAppointmentAppService s) =>
            s.RescheduleAsync(new(booked.Id, ClinicBuilder.At(11), ClinicBuilder.At(11, 30))));
        await _fixture.AsAsync(doctor.Actor, (IVisitService s) => s.SaveAsync(
            ClinicBuilder.Record(booked.Id, new MedicineRequest("Secretol", "1 a day", 5, null, null))));
        await _fixture.AsAsync(doctor.Actor, (IVisitService s) => s.SaveAsync(
            ClinicBuilder.Record(booked.Id) with { Diagnosis = "Something private", Pulse = 88 }));
        await _fixture.AsAsync(doctor.Actor, (IAppointmentAppService s) => s.CompleteAsync(new(booked.Id)));

        var entries = await EntriesAsync(patient);

        entries.Should().Contain(e => e.Subject == "Appointment" && e.Action == AuditEntry.Created && e.SubjectId == booked.Id);
        entries.Should().Contain(e => e.Subject == "Appointment" && e.Details == "Time" && e.ActorUserId == patient.UserId);
        entries.Should().Contain(e => e.Subject == "Appointment" && e.Details != null && e.Details.Contains("Status:") && e.ActorUserId == doctor.UserId);
        entries.Should().Contain(e => e.Subject == "Visit record" && e.Details == "Diagnosis, Vitals");
        entries.Should().Contain(e => e.Subject == "Prescribed medicine" && e.Action == AuditEntry.Created && e.SubjectId > 0);
        entries.Should().Contain(e => e.Subject == "Prescribed medicine" && e.Action == AuditEntry.Deleted);
        entries.Should().NotContain(e => e.Details != null && (e.Details.Contains("private") || e.Details.Contains("Secretol")));
        }

    [SkippableFact]
    public async Task A_change_that_fails_leaves_no_entry()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var rival = await _clinic.PatientAsync();
        await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        await FluentActions.Awaiting(() => _clinic.BookAsync(rival, doctor, ClinicBuilder.At(10))).Should().ThrowAsync<Exception>();

        (await EntriesAsync(rival)).Should().NotContain(e => e.Subject == "Appointment");
        }

    [SkippableFact]
    public async Task Patient_data_cannot_be_saved_where_its_entry_could_get_lost()
        {
        _fixture.SkipUnlessAvailable();
        var person = await _clinic.PatientAsync();
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
        (await db.Patients.SingleAsync(p => p.PatientId == person.RecordId)).BloodGroup = "O+";

        await FluentActions.Awaiting(() => db.SaveChangesAsync()).Should().ThrowAsync<InvalidOperationException>("it is not in a transaction");
        FluentActions.Invoking(() => db.SaveChanges()).Should().Throw<InvalidOperationException>("entries are written asynchronously");
        }

    [SkippableFact]
    public async Task Entries_cannot_be_changed_or_deleted()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        using var scope = _fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"DELETE FROM AuditEntries WHERE PatientId = {patient.RecordId}"))
            .Should().ThrowAsync<SqlException>().WithMessage("*cannot be changed*");
        await FluentActions.Awaiting(() => db.Database.ExecuteSqlAsync($"UPDATE AuditEntries SET ActorName = 'X' WHERE PatientId = {patient.RecordId}"))
            .Should().ThrowAsync<SqlException>();
        (await EntriesAsync(patient)).Should().NotBeEmpty();
        }

    [SkippableFact]
    public async Task Only_administrators_search_the_log()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        await FluentActions.Awaiting(() => _fixture.AsAsync(doctor.Actor, (IAuditLogService s) => s.SearchAsync(new(Today, Today))))
            .Should().ThrowAsync<ForbiddenException>();

        var admin = new Actor(1, "Admin", [Roles.Admin]);
        var found = await _fixture.AsAsync(admin, (IAuditLogService s) =>
            s.SearchAsync(new(Today.AddDays(-1), Today.AddDays(1), PatientId: patient.RecordId, Action: AuditEntry.Created)));

        found.Entries.Should().Contain(e => e.Subject == "Appointment" && e.PatientName == $"Patient {patient.Phone}");
        found.Entries.Should().OnlyContain(e => e.Action == AuditEntry.Created);
        }

    private async Task<List<AuditEntry>> EntriesAsync(ClinicBuilder.Person patient)
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .AuditEntries.AsNoTracking().Where(e => e.PatientId == patient.RecordId).ToListAsync();
        }
    }
