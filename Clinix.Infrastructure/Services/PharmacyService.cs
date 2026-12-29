using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Entities.Clinical;
using Clinix.Domain.Enums;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Infrastructure.Services;

public sealed class PharmacyService : IPharmacyService
    {
    /// <summary>Older prescriptions leave the queue. The patient should see a doctor again.</summary>
    public static readonly TimeSpan ValidFor = TimeSpan.FromDays(30);

    private const int MaxQueue = 100;

    private readonly ClinixDbContext _db;
    private readonly AccessGuard _guard;
    private readonly IAccessLog _accessLog;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;

    public PharmacyService(ClinixDbContext db, AccessGuard guard, IAccessLog accessLog, IUnitOfWork uow, TimeProvider clock)
        {
        _db = db;
        _guard = guard;
        _accessLog = accessLog;
        _uow = uow;
        _clock = clock;
        }

    public async Task<List<PharmacyQueueItemDto>> GetQueueAsync(string? search = null, CancellationToken ct = default)
        {
        await _guard.RequirePharmacyAsync(ct);

        var open = Valid().Where(v => v.Medicines.Any(m => !m.IsClosed && m.DispensedQuantity < m.Quantity));

        if (search?.Trim() is { Length: > 0 } term)
            open = open.Where(v => v.Appointment!.Patient!.User.FullName.Contains(term)
                                   || v.Appointment.Patient.User.Phone.Contains(term));

        return await open
            .OrderBy(v => v.CreatedAt)
            .Take(MaxQueue)
            .Select(v => new PharmacyQueueItemDto(
                v.Id, v.Appointment!.Patient!.User.FullName, v.Appointment.Patient.User.Phone,
                v.Appointment.Provider!.Name, v.CreatedAt,
                v.Medicines.Count(m => !m.IsClosed && m.DispensedQuantity < m.Quantity)))
            .ToListAsync(ct);
        }

    public async Task<PharmacyPrescriptionDto?> GetPrescriptionAsync(long visitId, CancellationToken ct = default)
        {
        var actor = await _guard.RequirePharmacyAsync(ct);

        var visit = await Valid()
            .Include(v => v.Medicines)
            .Include(v => v.Appointment!).ThenInclude(a => a.Provider)
            .Include(v => v.Appointment!).ThenInclude(a => a.Patient!).ThenInclude(p => p.User)
            .FirstOrDefaultAsync(v => v.Id == visitId, ct);
        if (visit is null) return null;

        await _accessLog.ViewedAsync(actor, "Prescription", visit.Id, visit.PatientId, ct);

        var patient = visit.Appointment!.Patient!;
        var age = new PatientSummaryDto(0, "", "", patient.DateOfBirth, null, null, null, null).Age;

        return new PharmacyPrescriptionDto(
            visit.Id, patient.User.FullName, patient.User.Phone, age, patient.KnownAllergies,
            visit.Appointment.Provider!.Name, visit.CreatedAt, VisitService.ToDtos(visit.Medicines));
        }

    public async Task<List<StockedMedicineDto>> GetStockedMedicinesAsync(CancellationToken ct = default)
        {
        await _guard.RequirePharmacyAsync(ct);
        return await StockedMedicines(_db).ToListAsync(ct);
        }

    /// <summary>Hands out a medicine and takes it out of stock. Both happen or neither does.</summary>
    public async Task DispenseAsync(DispenseRequest request, CancellationToken ct = default)
        {
        var actor = await _guard.RequirePharmacyAsync(ct);

        await ChangeAsync(request.PrescriptionItemId, async (item, token) =>
        {
            item.Dispense(request.Quantity, actor.Name, _clock.GetUtcNow());

            await StockLedger.MoveAsync(
                _db, request.InventoryItemId, request.Quantity, isInbound: false,
                $"Prescription {item.VisitRecordId}", actor.Name, token);
        }, ct);
        }

    public async Task CloseAsync(long prescriptionItemId, CancellationToken ct = default)
        {
        var actor = await _guard.RequirePharmacyAsync(ct);

        await ChangeAsync(prescriptionItemId, (item, _) =>
        {
            item.Close(actor.Name);
            return Task.CompletedTask;
        }, ct);
        }

    /// <summary>What can be prescribed or handed out. Equipment stays in the clinic.</summary>
    internal static IQueryable<StockedMedicineDto> StockedMedicines(ClinixDbContext db)
        => db.InventoryItems.AsNoTracking()
            .Where(i => i.Type != "Equipment")
            .OrderBy(i => i.Name)
            .Select(i => new StockedMedicineDto(i.Id, i.Name, i.Unit, i.CurrentStock));

    // Before the visit is completed the prescription is still a draft.
    private IQueryable<VisitRecord> Valid()
        {
        var oldest = _clock.GetUtcNow() - ValidFor;
        return _db.VisitRecords.AsNoTracking()
            .Where(v => v.Appointment!.Status == AppointmentStatus.Completed && v.CreatedAt > oldest);
        }

    private async Task ChangeAsync(
        long prescriptionItemId, Func<PrescriptionItem, CancellationToken, Task> change, CancellationToken ct)
        {
        try
            {
            await _uow.ExecuteInTransactionAsync(async token =>
            {
                var item = await _db.PrescriptionItems
                    .Include(i => i.VisitRecord)
                    .FirstOrDefaultAsync(i => i.Id == prescriptionItemId, token);

                if (item is null || !await Valid().AnyAsync(v => v.Id == item.VisitRecordId, token))
                    throw new BusinessRuleException("This prescription is no longer open. Go back to the list and reload it.");

                await change(item, token);
                return true;
            }, ct: ct);
            }
        catch (DbUpdateConcurrencyException)
            {
            throw new BusinessRuleException("Someone else has just handled this medicine. Reload the page.");
            }
        }
    }
