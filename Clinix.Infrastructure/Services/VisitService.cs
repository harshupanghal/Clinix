using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Mappers;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Entities;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Domain.Entities.Clinical;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Services;

public sealed class VisitService : IVisitService
    {
    private const int MaxMedicines = 30;
    private const int MaxHistory = 20;

    private readonly ClinixDbContext _db;
    private readonly AccessGuard _guard;
    private readonly IAccessLog _accessLog;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;

    public VisitService(ClinixDbContext db, AccessGuard guard, IAccessLog accessLog, IUnitOfWork uow, TimeProvider clock)
        {
        _db = db;
        _guard = guard;
        _accessLog = accessLog;
        _uow = uow;
        _clock = clock;
        }

    public async Task<VisitPageDto?> GetAsync(long appointmentId, CancellationToken ct = default)
        {
        var appointment = await _db.Appointments.AsNoTracking()
            .Include(a => a.Patient).ThenInclude(p => p!.User)
            .Include(a => a.Provider)
            .FirstOrDefaultAsync(a => a.Id == appointmentId, ct);
        if (appointment is null) return null;

        var actor = await _guard.RequireAppointmentPartyAsync(appointment, ct);
        EnsureVisitCanHappen(appointment);
        await _accessLog.ViewedAsync(actor, "Visit record", appointment.Id, appointment.PatientId, ct);

        var isPatient = actor.IsInRole(Roles.Patient);

        // Until the doctor completes the visit, what they have written is a draft.
        var visit = isPatient && appointment.Status != AppointmentStatus.Completed
            ? null
            : await _db.VisitRecords.AsNoTracking()
                .Include(v => v.Medicines)
                .FirstOrDefaultAsync(v => v.AppointmentId == appointmentId, ct);

        var doctor = await _db.Doctors.AsNoTracking()
            .Where(d => d.ProviderId == appointment.ProviderId)
            .Select(d => new DoctorCredentialsDto(d.User.FullName, d.Degree, d.Specialty, d.LicenseNumber))
            .FirstOrDefaultAsync(ct);

        var isAuthor = actor.IsInRole(Roles.Doctor);
        var editable = visit?.IsEditable(_clock.GetUtcNow(), appointment.Status.BlocksSlot()) ?? true;

        return new VisitPageDto(
            appointment.ToDto(),
            doctor ?? new DoctorCredentialsDto(appointment.Provider!.Name, null, appointment.Provider.Specialty, null),
            Summarize(appointment.Patient!),
            visit is null ? null : ToDto(visit),
            CanEdit: isAuthor && editable,
            CanCorrect: isAuthor && visit is not null && !editable,
            isPatient ? [] : await GetHistoryAsync(appointment, ct));
        }

    public async Task SaveAsync(SaveVisitRequest request, CancellationToken ct = default)
        {
        Limit(request.Diagnosis, 1000, "diagnosis");
        Limit(request.Complaint, 1000, "complaint");
        Limit(request.Advice, 2000, "advice");
        if (request.Medicines.Count > MaxMedicines)
            throw new BusinessRuleException($"A prescription can have at most {MaxMedicines} medicines.");
        foreach (var medicine in request.Medicines)
            {
            Limit(medicine.Medicine, 200, "medicine name");
            Limit(medicine.Dosage, 200, "dosage");
            Limit(medicine.Instructions, 300, "instructions");
            }

        var vitals = VitalSigns.Create(
            request.TemperatureC, request.Systolic, request.Diastolic, request.Pulse, request.WeightKg);

        await ChangeAsync(async token =>
        {
            var appointment = await FindOwnAppointmentAsync(request.AppointmentId, token);
            EnsureVisitCanHappen(appointment);

            var now = _clock.GetUtcNow();
            var record = await FindRecordAsync(request.AppointmentId, token);
            if (record is null)
                {
                record = VisitRecord.For(appointment, now);
                _db.VisitRecords.Add(record);
                }

            record.Write(request.Diagnosis, request.Complaint, request.Advice, vitals, now,
                isDraft: appointment.Status.BlocksSlot());

            if (!IsSamePrescription(record, request.Medicines))
                record.Prescribe(request.Medicines
                    .Select(m => PrescriptionItem.Create(m.Medicine, m.Dosage, m.Quantity, m.Days, m.Instructions))
                    .ToList());
        }, ct);
        }

    public async Task AddCorrectionAsync(long appointmentId, string text, CancellationToken ct = default)
        {
        Limit(text, 1000, "correction");

        await ChangeAsync(async token =>
        {
            var appointment = await FindOwnAppointmentAsync(appointmentId, token);
            var record = await FindRecordAsync(appointmentId, token)
                ?? throw new BusinessRuleException("There is no record to correct yet.");

            record.AddCorrection(text, appointment.Provider?.Name ?? "Doctor", _clock.GetUtcNow());
        }, ct);
        }

    public async Task<List<StockedMedicineDto>> GetStockedMedicinesAsync(CancellationToken ct = default)
        {
        await _guard.RequireAnyRoleAsync(ct, Roles.Doctor);
        return await PharmacyService.StockedMedicines(_db).ToListAsync(ct);
        }

    // Only the doctor who saw the patient writes the record. Not even an administrator.
    private async Task<Appointment> FindOwnAppointmentAsync(long appointmentId, CancellationToken ct)
        {
        var appointment = await _db.Appointments.Include(a => a.Provider)
            .FirstOrDefaultAsync(a => a.Id == appointmentId, ct)
            ?? throw new KeyNotFoundException("Appointment not found.");

        await _guard.RequireTreatingDoctorAsync(appointment.ProviderId, ct);
        return appointment;
        }

    private Task<VisitRecord?> FindRecordAsync(long appointmentId, CancellationToken ct)
        => _db.VisitRecords.Include(v => v.Medicines).FirstOrDefaultAsync(v => v.AppointmentId == appointmentId, ct);

    private async Task ChangeAsync(Func<CancellationToken, Task> change, CancellationToken ct)
        {
        try
            {
            await _uow.ExecuteInTransactionAsync(async token =>
            {
                await change(token);
                return true;
            }, ct: ct);
            }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException or UniqueConstraintException)
            {
            throw new BusinessRuleException("This record was changed somewhere else. Reload the page and try again.");
            }
        }

    private async Task<List<PastVisitDto>> GetHistoryAsync(Appointment current, CancellationToken ct)
        {
        var past = await _db.VisitRecords.AsNoTracking()
            .Where(v => v.PatientId == current.PatientId && v.AppointmentId != current.Id
                        && v.Appointment!.Status == AppointmentStatus.Completed)
            .OrderByDescending(v => v.Appointment!.When.Start)
            .Take(MaxHistory)
            .Select(v => new
                {
                v.AppointmentId,
                v.Appointment!.When.Start,
                Doctor = v.Appointment.Provider!.Name,
                v.Diagnosis,
                Medicines = v.Medicines.OrderBy(m => m.Id).Select(m => m.Medicine + " – " + m.Dosage).ToList()
                })
            .ToListAsync(ct);

        return past.Select(v => new PastVisitDto(v.AppointmentId, v.Start, v.Doctor, v.Diagnosis, v.Medicines)).ToList();
        }

    private static void EnsureVisitCanHappen(Appointment appointment)
        {
        if (!appointment.Status.BlocksSlot() && appointment.Status != AppointmentStatus.Completed)
            throw new BusinessRuleException("This visit did not take place, so it has no record.");
        }

    private static bool IsSamePrescription(VisitRecord record, IReadOnlyList<MedicineRequest> requested)
        => record.Medicines.OrderBy(m => m.Id)
            .Select(m => (m.Medicine, m.Dosage, m.Quantity, m.Days, m.Instructions ?? ""))
            .SequenceEqual(requested
                .Select(m => (m.Medicine.Trim(), m.Dosage.Trim(), m.Quantity, m.Days, m.Instructions?.Trim() ?? "")));

    private static void Limit(string? text, int max, string what)
        {
        if (text?.Length > max) throw new BusinessRuleException($"The {what} cannot be longer than {max} characters.");
        }

    private static PatientSummaryDto Summarize(Patient p)
        => new(p.PatientId, p.User.FullName, p.User.Phone, p.DateOfBirth, p.Gender, p.BloodGroup,
            p.KnownAllergies, p.ExistingConditions);

    private static VisitDto ToDto(VisitRecord v)
        => new(v.Id, v.Diagnosis, v.Complaint, v.Advice,
            v.Vitals.TemperatureC, v.Vitals.Systolic, v.Vitals.Diastolic, v.Vitals.Pulse, v.Vitals.WeightKg,
            v.Addenda, v.CreatedAt, v.UpdatedAt, v.MedicinesLocked, ToDtos(v.Medicines));

    internal static List<PrescriptionItemDto> ToDtos(IEnumerable<PrescriptionItem> medicines)
        => medicines.OrderBy(m => m.Id)
            .Select(m => new PrescriptionItemDto(
                m.Id, m.Medicine, m.Dosage, m.Instructions, m.Days, m.Quantity, m.DispensedQuantity, m.IsClosed, m.Remaining))
            .ToList();
    }
