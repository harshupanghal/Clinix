using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Exceptions;
using Clinix.Infrastructure.Persistence;
using Clinix.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Clinical;

[Collection(nameof(ClinixDatabaseCollection))]
public class VisitAndPharmacyTests
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public VisitAndPharmacyTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task Patients_read_their_record_only_after_the_visit_is_completed()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        await As(doctor.Actor, (IVisitService s) => s.SaveAsync(ClinicBuilder.Record(booked.Id)));
        (await As(patient.Actor, (IVisitService s) => s.GetAsync(booked.Id)))!.Visit.Should().BeNull("it is still a draft");

        await As(doctor.Actor, (IAppointmentAppService s) => s.CompleteAsync(new(booked.Id)));
        var page = (await As(patient.Actor, (IVisitService s) => s.GetAsync(booked.Id)))!;

        page.Visit!.Diagnosis.Should().Be("Migraine");
        page.Visit.WeightKg.Should().Be(65.5m);
        page.CanEdit.Should().BeFalse();
        page.Doctor.LicenseNumber.Should().Be($"LIC{doctor.Phone}");
        }

    [SkippableFact]
    public async Task Only_the_treating_doctor_writes_and_only_the_people_involved_read()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var visited = await _clinic.CompletedVisitAsync(patient, doctor);
        var admin = new Actor(1, "Admin", [Roles.Admin]);
        var receptionist = await _clinic.StaffAsync(Roles.Receptionist);
        var chemist = await _clinic.StaffAsync(Roles.Chemist);

        foreach (var actor in new[] { (await _clinic.DoctorAsync()).Actor, (await _clinic.PatientAsync()).Actor, receptionist.Actor, chemist.Actor })
            await Fails<ForbiddenException>(actor, (IVisitService s) => s.GetAsync(visited));

        foreach (var actor in new[] { (await _clinic.DoctorAsync()).Actor, patient.Actor, receptionist.Actor, admin })
            {
            await Fails<ForbiddenException>(actor, (IVisitService s) => s.SaveAsync(ClinicBuilder.Record(visited)));
            await Fails<ForbiddenException>(actor, (IVisitService s) => s.AddCorrectionAsync(visited, "Changed"));
            }

        foreach (var actor in new[] { doctor.Actor, patient.Actor, receptionist.Actor })
            {
            await Fails<ForbiddenException>(actor, (IPharmacyService s) => s.GetQueueAsync());
            await Fails<ForbiddenException>(actor, (IPharmacyService s) => s.DispenseAsync(new(1, 1, 1)));
            await Fails<ForbiddenException>(actor, (IPharmacyService s) => s.CloseAsync(1));
            }
        }

    [SkippableFact]
    public async Task A_new_doctor_sees_earlier_visits()
        {
        _fixture.SkipUnlessAvailable();
        var patient = await _clinic.PatientAsync();
        await _clinic.CompletedVisitAsync(patient, await _clinic.DoctorAsync(), "Ibuprofen");
        var next = await _clinic.DoctorAsync();
        var booked = await _clinic.BookAsync(patient, next, ClinicBuilder.At(12));

        var page = (await As(next.Actor, (IVisitService s) => s.GetAsync(booked.Id)))!;

        var past = page.History.Should().ContainSingle().Subject;
        past.Diagnosis.Should().Be("Migraine");
        past.Medicines.Should().ContainSingle().Which.Should().StartWith("Ibuprofen");
        }

    [SkippableFact]
    public async Task After_a_day_the_record_only_takes_corrections()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var visited = await _clinic.CompletedVisitAsync(await _clinic.PatientAsync(), doctor);
        await As(doctor.Actor, (IVisitService s) => s.SaveAsync(
            ClinicBuilder.Record(visited, new MedicineRequest("Paracetamol", "2 a day", 10, 5, null))));

        using (var scope = _fixture.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Database.ExecuteSqlAsync(
                $"UPDATE VisitRecords SET CreatedAt = DATEADD(hour, -25, CreatedAt) WHERE AppointmentId = {visited}");

        await Fails<DomainRuleException>(doctor.Actor, (IVisitService s) => s.SaveAsync(ClinicBuilder.Record(visited)));
        await As(doctor.Actor, (IVisitService s) => s.AddCorrectionAsync(visited, "The left side, not the right."));

        var page = (await As(doctor.Actor, (IVisitService s) => s.GetAsync(visited)))!;
        page.CanEdit.Should().BeFalse();
        page.CanCorrect.Should().BeTrue();
        page.Visit!.Diagnosis.Should().Be("Migraine");
        page.Visit.Corrections.Should().Contain("The left side");
        page.Visit.Medicines.Should().ContainSingle().Which.Dosage.Should().Be("2 a day");
        }

    [SkippableFact]
    public async Task A_cancelled_appointment_has_no_record()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));
        await As(patient.Actor, (IAppointmentAppService s) => s.CancelAsync(new(booked.Id, null)));

        await Fails<BusinessRuleException>(doctor.Actor, (IVisitService s) => s.SaveAsync(ClinicBuilder.Record(booked.Id)));
        }

    [SkippableFact]
    public async Task Dispensing_takes_the_medicine_out_of_stock_and_locks_the_prescription()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var chemist = (await _clinic.StaffAsync(Roles.Chemist)).Actor;
        var visited = await _clinic.CompletedVisitAsync(await _clinic.PatientAsync(), doctor, quantity: 10);
        var stockId = await _clinic.StockAsync("Paracetamol", 6);
        var (visitId, itemId) = await PrescriptionAsync(visited);

        await Fails<InsufficientStockException>(chemist, (IPharmacyService s) => s.DispenseAsync(new(itemId, stockId, 7)));
        (await StockOfAsync(stockId)).Should().Be(6);
        (await PrescriptionOfAsync(chemist, visitId)).DispensedQuantity.Should().Be(0, "nothing was handed out");

        await As(chemist, (IPharmacyService s) => s.DispenseAsync(new(itemId, stockId, 4)));
        (await StockOfAsync(stockId)).Should().Be(2);
        (await PrescriptionOfAsync(chemist, visitId)).Remaining.Should().Be(6);

        await Fails<DomainRuleException>(chemist, (IPharmacyService s) => s.DispenseAsync(new(itemId, stockId, 7)));
        await Fails<DomainRuleException>(doctor.Actor, (IVisitService s) => s.SaveAsync(ClinicBuilder.Record(visited)));

        await As(chemist, (IPharmacyService s) => s.CloseAsync(itemId));
        (await As(chemist, (IPharmacyService s) => s.GetQueueAsync())).Should().NotContain(q => q.VisitId == visitId);

        using var scope = _fixture.CreateScope();
        var ledger = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .InventoryTransactions.Where(t => t.InventoryItemId == stockId && t.TransactionType == "OUT").ToListAsync();
        ledger.Should().ContainSingle().Which.Quantity.Should().Be(4);
        }

    [SkippableFact]
    public async Task Two_chemists_cannot_hand_out_the_same_medicine_twice()
        {
        _fixture.SkipUnlessAvailable();
        var chemist = (await _clinic.StaffAsync(Roles.Chemist)).Actor;
        var visited = await _clinic.CompletedVisitAsync(await _clinic.PatientAsync(), await _clinic.DoctorAsync(), quantity: 10);
        var stockId = await _clinic.StockAsync("Paracetamol", 100);
        var (_, itemId) = await PrescriptionAsync(visited);

        var handedOut = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
            await Record.ExceptionAsync(() => As(chemist, (IPharmacyService s) => s.DispenseAsync(new(itemId, stockId, 10)))) is null));

        handedOut.Count(ok => ok).Should().Be(1);
        (await StockOfAsync(stockId)).Should().Be(90);
        }

    [SkippableFact]
    public async Task The_pharmacy_does_not_see_drafts()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var chemist = (await _clinic.StaffAsync(Roles.Chemist)).Actor;
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));
        await As(doctor.Actor, (IVisitService s) => s.SaveAsync(
            ClinicBuilder.Record(booked.Id, new MedicineRequest("Paracetamol", "1 a day", 5, null, null))));
        var (visitId, itemId) = await PrescriptionAsync(booked.Id);

        (await As(chemist, (IPharmacyService s) => s.GetQueueAsync(patient.Phone))).Should().BeEmpty();
        (await As(chemist, (IPharmacyService s) => s.GetPrescriptionAsync(visitId))).Should().BeNull();
        await Fails<BusinessRuleException>(chemist, (IPharmacyService s) => s.DispenseAsync(new(itemId, 1, 1)));
        }

    private async Task<(long VisitId, long ItemId)> PrescriptionAsync(long appointmentId)
        {
        using var scope = _fixture.CreateScope();
        var item = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().PrescriptionItems.AsNoTracking()
            .SingleAsync(i => i.VisitRecord!.AppointmentId == appointmentId);
        return (item.VisitRecordId, item.Id);
        }

    private async Task<PrescriptionItemDto> PrescriptionOfAsync(Actor chemist, long visitId)
        => (await As(chemist, (IPharmacyService s) => s.GetPrescriptionAsync(visitId)))!.Medicines.Single();

    private async Task<int> StockOfAsync(int itemId)
        {
        using var scope = _fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .InventoryItems.Where(i => i.Id == itemId).Select(i => i.CurrentStock).SingleAsync();
        }

    private Task As<TService>(Actor actor, Func<TService, Task> act) where TService : notnull => _fixture.AsAsync(actor, act);
    private Task<T> As<TService, T>(Actor actor, Func<TService, Task<T>> act) where TService : notnull => _fixture.AsAsync(actor, act);

    private async Task Fails<TException>(Actor actor, Func<IVisitService, Task> act) where TException : Exception
        => await FluentActions.Awaiting(() => _fixture.AsAsync(actor, act)).Should().ThrowAsync<TException>();

    private async Task Fails<TException>(Actor actor, Func<IPharmacyService, Task> act) where TException : Exception
        => await FluentActions.Awaiting(() => _fixture.AsAsync(actor, act)).Should().ThrowAsync<TException>();
    }
