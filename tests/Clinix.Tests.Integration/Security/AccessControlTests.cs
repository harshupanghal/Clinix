using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration.Security;

/// <summary>Who may do what to whose records, checked at the service boundary.</summary>
[Collection(nameof(ClinixDatabaseCollection))]
public class AccessControlTests
    {
    private readonly ClinixDatabaseFixture _fixture;
    private readonly ClinicBuilder _clinic;

    public AccessControlTests(ClinixDatabaseFixture fixture)
        {
        _fixture = fixture;
        _clinic = new ClinicBuilder(fixture);
        }

    [SkippableFact]
    public async Task A_patient_cannot_see_or_change_another_patients_appointment()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var owner = await _clinic.PatientAsync();
        var stranger = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(owner, doctor, ClinicBuilder.At(10));

        await ForbiddenAsync(stranger.Actor, (IAppointmentAppService s) => s.GetByIdAsync(booked.Id));
        await ForbiddenAsync(stranger.Actor, (IAppointmentAppService s) => s.GetByPatientAsync(owner.RecordId));
        await ForbiddenAsync(stranger.Actor, (IAppointmentAppService s) => s.CancelAsync(new CancelAppointmentRequest(booked.Id, null)));
        await ForbiddenAsync(stranger.Actor, (IAppointmentAppService s) => s.RescheduleAsync(
            new RescheduleAppointmentRequest(booked.Id, ClinicBuilder.At(11), ClinicBuilder.At(11, 30))));

        using var scope = _fixture.CreateScope(owner.Actor);
        (await scope.ServiceProvider.GetRequiredService<IAppointmentAppService>().GetByIdAsync(booked.Id))
            .Should().NotBeNull("the owner still sees an unchanged appointment");
        }

    [SkippableFact]
    public async Task A_patient_cannot_book_in_someone_elses_name()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var victim = await _clinic.PatientAsync();
        var stranger = await _clinic.PatientAsync();

        var attempt = () => _clinic.BookAsync(victim, doctor, ClinicBuilder.At(10), by: stranger.Actor);

        await attempt.Should().ThrowAsync<ForbiddenException>();
        }

    [SkippableFact]
    public async Task A_doctor_controls_only_their_own_calendar()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var otherDoctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();
        var booked = await _clinic.BookAsync(patient, doctor, ClinicBuilder.At(10));

        await ForbiddenAsync(otherDoctor.Actor, (IDoctorActionsAppService s) => s.ApproveAsync(booked.Id));
        await ForbiddenAsync(patient.Actor, (IDoctorActionsAppService s) => s.ApproveAsync(booked.Id));
        await ForbiddenAsync(otherDoctor.Actor, (IAppointmentAppService s) => s.CompleteAsync(new CompleteAppointmentRequest(booked.Id)));
        await ForbiddenAsync(otherDoctor.Actor, (IProviderAppService s) => s.UpdateWorkingHoursAsync(
            new UpdateProviderWorkingHoursRequest(doctor.RecordId, DateTime.Today.AddHours(1), DateTime.Today.AddHours(2))));

        using var scope = _fixture.CreateScope(doctor.Actor);
        (await scope.ServiceProvider.GetRequiredService<IDoctorActionsAppService>().ApproveAsync(booked.Id)).Should().BeTrue();
        }

    [SkippableFact]
    public async Task Only_administrators_manage_users()
        {
        _fixture.SkipUnlessAvailable();
        var doctor = await _clinic.DoctorAsync();
        var patient = await _clinic.PatientAsync();

        await ForbiddenAsync(doctor.Actor, (IUserManagementService s) => s.GetAllUsersAsync());
        await ForbiddenAsync(patient.Actor, (IUserManagementService s) => s.DeleteUserAsync(doctor.UserId));
        await ForbiddenAsync(patient.Actor, (IAccountService s) => s.ResetPasswordAsync(doctor.UserId, "Another-1!"));
        await ForbiddenAsync(patient.Actor, (IPatientDashboardService s) => s.GetDashboardAsync(doctor.UserId, default));
        }

    [SkippableFact]
    public async Task Receptionists_may_look_at_stock_but_only_chemists_move_it()
        {
        _fixture.SkipUnlessAvailable();
        var receptionist = new Actor(1, "R", [Roles.Staff, Roles.Receptionist]);
        var chemist = new Actor(2, "C", [Roles.Staff, Roles.Chemist]);

        int itemId;
        using (var scope = _fixture.CreateScope(chemist))
            {
            var stock = scope.ServiceProvider.GetRequiredService<IInventoryService>();
            itemId = (await stock.AddItemAsync(new()
                {
                Name = "Gauze", Type = "Consumable", Category = "Dressing", Unit = "Pack", CurrentStock = 5, MinStock = 1
                })).Id;
            }

        await ForbiddenAsync(receptionist, (IInventoryService s) => s.StockOutAsync(itemId, 1));

        using (var scope = _fixture.CreateScope(receptionist))
            (await scope.ServiceProvider.GetRequiredService<IInventoryService>().GetInventoryAsync()).Should().NotBeEmpty();

        // Ten people take one of five packs at once: five get one, and stock never goes below zero.
        var taken = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var scope = _fixture.CreateScope(chemist);
            return await Record.ExceptionAsync(() =>
                scope.ServiceProvider.GetRequiredService<IInventoryService>().StockOutAsync(itemId, 1)) is null;
        }));

        taken.Count(ok => ok).Should().Be(5);
        using var check = _fixture.CreateScope();
        (await check.ServiceProvider.GetRequiredService<ClinixDbContext>().InventoryItems.AsNoTracking()
            .SingleAsync(i => i.Id == itemId)).CurrentStock.Should().Be(0);
        }

    private async Task ForbiddenAsync<TService>(Actor actor, Func<TService, Task> action) where TService : notnull
        {
        using var scope = _fixture.CreateScope(actor);
        var service = scope.ServiceProvider.GetRequiredService<TService>();
        await FluentActions.Awaiting(() => action(service)).Should().ThrowAsync<ForbiddenException>();
        }
    }
