using Clinix.Application.Common;
using Clinix.Application.Dtos;
using Clinix.Application.Dtos.Patient;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Clinix.Tests.Integration;

/// <summary>Creates people and bookings through the application's own services.</summary>
public sealed class ClinicBuilder(ClinixDatabaseFixture fixture)
    {
    private static int _next = 10_000;

    public sealed record Person(long UserId, long RecordId, string Phone, Actor Actor);

    /// <summary>A clinic-local time on a day that is safely in the future.</summary>
    public static DateTimeOffset At(int hour, int minute = 0, int daysAhead = 40)
        => ClinicTime.At(DateTime.Today.AddDays(daysAhead).AddHours(hour).AddMinutes(minute));

    public async Task<Person> PatientAsync()
        {
        var phone = NextPhone();
        using var scope = fixture.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IRegistrationService>().RegisterPatientAsync(
            new RegisterPatientRequest
                {
                FullName = $"Patient {phone}",
                Email = $"p{phone}@example.com",
                Phone = phone,
                Password = ClinixDatabaseFixture.Password
                });
        result.IsSuccess.Should().BeTrue(result.Error);

        var patient = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .Patients.AsNoTracking().SingleAsync(p => p.User.Phone == phone);
        return new(patient.UserId, patient.PatientId, phone,
            new Actor(patient.UserId, "Patient", [Roles.Patient], PatientId: patient.PatientId));
        }

    /// <summary>A doctor working 09:00 to 17:00 every day.</summary>
    public async Task<Person> DoctorAsync()
        {
        var phone = NextPhone();
        using var scope = fixture.CreateScope();

        var week = Enum.GetValues<DayOfWeek>()
            .Select(d => new DoctorScheduleDto(d, TimeSpan.FromHours(9), TimeSpan.FromHours(17), true))
            .ToList();

        var result = await scope.ServiceProvider.GetRequiredService<IRegistrationService>().CreateDoctorAsync(
            new CreateDoctorRequest(
                $"Doctor {phone}", $"d{phone}@example.com", phone, ClinixDatabaseFixture.Password,
                "MBBS", "Cardiology", $"LIC{phone}", 5, "1", "1", 500, null, week));
        result.IsSuccess.Should().BeTrue(result.Error);

        var doctor = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .Doctors.AsNoTracking().SingleAsync(d => d.User.Phone == phone);
        var providerId = doctor.ProviderId;
        return new(doctor.UserId, providerId, phone,
            new Actor(doctor.UserId, "Doctor", [Roles.Doctor], ProviderId: providerId));
        }

    /// <summary>A receptionist or chemist.</summary>
    public async Task<Person> StaffAsync(string position)
        {
        var phone = NextPhone();
        using var scope = fixture.CreateScope();

        var result = await scope.ServiceProvider.GetRequiredService<IRegistrationService>().CreateStaffAsync(
            new CreateStaffRequest(
                $"{position} {phone}", $"s{phone}@example.com", phone, ClinixDatabaseFixture.Password,
                position, null, null, null, null, null));
        result.IsSuccess.Should().BeTrue(result.Error);

        var userId = await scope.ServiceProvider.GetRequiredService<ClinixDbContext>()
            .Users.Where(u => u.Phone == phone).Select(u => u.Id).SingleAsync();
        return new(userId, 0, phone, new Actor(userId, position, [Roles.Staff, position]));
        }

    /// <summary>A completed visit with one prescribed medicine. Returns the appointment's id.</summary>
    public async Task<long> CompletedVisitAsync(Person patient, Person doctor, string medicine = "Paracetamol", int quantity = 10)
        {
        var booked = await BookAsync(patient, doctor, At(14));
        using var scope = fixture.CreateScope(doctor.Actor);
        await scope.ServiceProvider.GetRequiredService<IVisitService>()
            .SaveAsync(Record(booked.Id, new MedicineRequest(medicine, "1 a day", quantity, 5, null)));
        await scope.ServiceProvider.GetRequiredService<IAppointmentAppService>()
            .CompleteAsync(new CompleteAppointmentRequest(booked.Id));
        return booked.Id;
        }

    public static SaveVisitRequest Record(long appointmentId, params MedicineRequest[] medicines)
        => new(appointmentId, "Migraine", "Headache", "Rest", 36.9m, 120, 80, 70, 65.5m, medicines);

    public async Task<int> StockAsync(string name, int quantity)
        {
        using var scope = fixture.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IInventoryService>().AddItemAsync(new()
            {
            Name = name, Type = "Medicine", Category = "Test", Unit = "Tablets", CurrentStock = quantity, MinStock = 1
            })).Id;
        }

    public async Task<AppointmentDto> BookAsync(Person patient, Person doctor, DateTimeOffset start, Actor? by = null)
        {
        using var scope = fixture.CreateScope(by ?? patient.Actor);
        return await scope.ServiceProvider.GetRequiredService<IAppointmentAppService>().ScheduleAsync(
            new ScheduleAppointmentRequest(
                patient.RecordId, doctor.RecordId, AppointmentType.Consultation, start, start.AddMinutes(30), null));
        }

    public static string NextPhone() => $"97{Interlocked.Increment(ref _next):D8}";
    }
