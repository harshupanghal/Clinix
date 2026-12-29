using Clinix.Application.Common;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Common;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Services;

public sealed class FrontDeskService : IFrontDeskService
    {
    private const int MinSearchLength = 3;
    private const int MaxResults = 20;

    private readonly ClinixDbContext _db;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly IRegistrationService _registration;
    private readonly TimeProvider _clock;

    public FrontDeskService(
        ClinixDbContext db, AccessGuard guard, IUnitOfWork uow, IRegistrationService registration, TimeProvider clock)
        {
        _db = db;
        _guard = guard;
        _uow = uow;
        _registration = registration;
        _clock = clock;
        }

    public async Task<List<FrontDeskRowDto>> GetDayAsync(DateOnly day, CancellationToken ct = default)
        {
        await _guard.RequireFrontDeskAsync(ct);

        var start = ClinicTime.At(day, TimeSpan.Zero);
        var end = ClinicTime.At(day.AddDays(1), TimeSpan.Zero);

        return await _db.Appointments.AsNoTracking()
            .Where(a => a.When.Start >= start && a.When.Start < end)
            .OrderBy(a => a.When.Start).ThenBy(a => a.Provider!.Name)
            .Select(a => new FrontDeskRowDto(
                a.Id, a.PatientId, a.Patient!.User.FullName, a.Patient.User.Phone, a.Provider!.Name,
                a.When.Start, a.When.End, a.Status, a.CheckedInAt))
            .ToListAsync(ct);
        }

    public Task CheckInAsync(long appointmentId, CancellationToken ct = default)
        => ChangeAsync(appointmentId, a => a.CheckIn(_clock.GetUtcNow()), ct);

    public Task UndoCheckInAsync(long appointmentId, CancellationToken ct = default)
        => ChangeAsync(appointmentId, a => a.UndoCheckIn(), ct);

    /// <summary>Finds patients by part of their name or phone number. Too short a term would list everybody.</summary>
    public async Task<List<PatientSearchResultDto>> SearchPatientsAsync(string term, CancellationToken ct = default)
        {
        await _guard.RequireFrontDeskAsync(ct);

        var name = term?.Trim() ?? string.Empty;
        if (name.Length < MinSearchLength) return [];

        var digits = PhoneNumbers.Normalize(name);
        var byPhone = digits.Length >= MinSearchLength;

        return await Found(ActivePatients()
                .Where(p => p.User.FullName.Contains(name) || (byPhone && p.User.Phone.Contains(digits)))
                .OrderBy(p => p.User.FullName)
                .Take(MaxResults))
            .ToListAsync(ct);
        }

    public async Task<PatientSearchResultDto?> GetPatientAsync(long patientId, CancellationToken ct = default)
        {
        await _guard.RequirePatientOrFrontDeskAsync(patientId, ct);
        return await Found(ActivePatients().Where(p => p.PatientId == patientId)).FirstOrDefaultAsync(ct);
        }

    public Task<Result<long>> RegisterPatientAsync(WalkInPatientRequest request, CancellationToken ct = default)
        => _registration.RegisterWalkInAsync(request, ct);

    private IQueryable<Patient> ActivePatients()
        => _db.Patients.AsNoTracking().Where(p => !p.User.IsDeleted);

    private static IQueryable<PatientSearchResultDto> Found(IQueryable<Patient> patients)
        => patients.Select(p => new PatientSearchResultDto(p.PatientId, p.User.FullName, p.User.Phone, p.DateOfBirth));

    private async Task ChangeAsync(long appointmentId, Action<Appointment> change, CancellationToken ct)
        {
        await _guard.RequireFrontDeskAsync(ct);

        await _uow.ExecuteInTransactionAsync(async token =>
        {
            var appointment = await _db.Appointments.FirstOrDefaultAsync(a => a.Id == appointmentId, token)
                ?? throw new KeyNotFoundException("Appointment not found.");
            change(appointment);
            return true;
        }, ct: ct);
        }
    }
