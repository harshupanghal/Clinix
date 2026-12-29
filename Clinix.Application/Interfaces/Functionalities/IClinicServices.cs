using Clinix.Application.DTOs;
using Clinix.Domain.Common;

namespace Clinix.Application.Interfaces;

/// <summary>Visit records and prescriptions, for the doctor who writes them and the patient they are about.</summary>
public interface IVisitService
    {
    /// <summary>Null when there is no such appointment. Patients see a record only once the visit is completed.</summary>
    Task<VisitPageDto?> GetAsync(long appointmentId, CancellationToken ct = default);
    Task SaveAsync(SaveVisitRequest request, CancellationToken ct = default);
    Task AddCorrectionAsync(long appointmentId, string text, CancellationToken ct = default);
    Task<List<StockedMedicineDto>> GetStockedMedicinesAsync(CancellationToken ct = default);
    }

/// <summary>Handing out prescribed medicines, which also takes them out of stock.</summary>
public interface IPharmacyService
    {
    Task<List<PharmacyQueueItemDto>> GetQueueAsync(string? search = null, CancellationToken ct = default);
    Task<PharmacyPrescriptionDto?> GetPrescriptionAsync(long visitId, CancellationToken ct = default);
    Task<List<StockedMedicineDto>> GetStockedMedicinesAsync(CancellationToken ct = default);
    Task DispenseAsync(DispenseRequest request, CancellationToken ct = default);
    Task CloseAsync(long prescriptionItemId, CancellationToken ct = default);
    }

/// <summary>Reception: today's arrivals, finding patients and registering those who walk in.</summary>
public interface IFrontDeskService
    {
    Task<List<FrontDeskRowDto>> GetDayAsync(DateOnly day, CancellationToken ct = default);
    Task CheckInAsync(long appointmentId, CancellationToken ct = default);
    Task UndoCheckInAsync(long appointmentId, CancellationToken ct = default);
    Task<List<PatientSearchResultDto>> SearchPatientsAsync(string term, CancellationToken ct = default);
    Task<PatientSearchResultDto?> GetPatientAsync(long patientId, CancellationToken ct = default);
    Task<Result<long>> RegisterPatientAsync(WalkInPatientRequest request, CancellationToken ct = default);
    }

public interface ITimeOffAppService
    {
    /// <summary>Current and future time off, soonest first.</summary>
    Task<List<TimeOffDto>> GetAsync(long providerId, CancellationToken ct = default);
    Task<TimeOffResult> AddAsync(AddTimeOffRequest request, CancellationToken ct = default);
    Task RemoveAsync(long timeOffId, CancellationToken ct = default);
    }

public interface IAuditLogService
    {
    Task<AuditPageDto> SearchAsync(AuditSearchRequest request, CancellationToken ct = default);
    }
