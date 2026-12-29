using Clinix.Domain.Enums;

namespace Clinix.Application.DTOs;

/// <summary>Everything the visit page shows: the patient, this visit and the ones before it.</summary>
public sealed record VisitPageDto(
    AppointmentDto Appointment, DoctorCredentialsDto Doctor, PatientSummaryDto Patient, VisitDto? Visit, bool CanEdit, bool CanCorrect,
    IReadOnlyList<PastVisitDto> History);

/// <summary>Printed on a prescription, so a pharmacy elsewhere can tell who wrote it.</summary>
public sealed record DoctorCredentialsDto(string Name, string? Degree, string? Specialty, string? LicenseNumber);

public sealed record PatientSummaryDto(
    long PatientId, string Name, string Phone, DateTime? DateOfBirth, string? Gender, string? BloodGroup,
    string? KnownAllergies, string? ExistingConditions)
    {
    public int? Age
        {
        get
            {
            if (DateOfBirth is not { } born) return null;
            var today = DateTime.Today;
            return today.Year - born.Year - (born.Date > today.AddYears(born.Year - today.Year) ? 1 : 0);
            }
        }
    }

public sealed record VisitDto(
    long Id, string Diagnosis, string? Complaint, string? Advice,
    decimal? TemperatureC, int? Systolic, int? Diastolic, int? Pulse, decimal? WeightKg,
    string? Corrections, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    bool MedicinesLocked, IReadOnlyList<PrescriptionItemDto> Medicines);

public sealed record PrescriptionItemDto(
    long Id, string Medicine, string Dosage, string? Instructions, int? Days, int Quantity,
    int DispensedQuantity, bool IsClosed, int Remaining);

public sealed record PastVisitDto(
    long AppointmentId, DateTimeOffset Date, string DoctorName, string Diagnosis, IReadOnlyList<string> Medicines);

public sealed record SaveVisitRequest(
    long AppointmentId, string Diagnosis, string? Complaint, string? Advice,
    decimal? TemperatureC, int? Systolic, int? Diastolic, int? Pulse, decimal? WeightKg,
    IReadOnlyList<MedicineRequest> Medicines);

public sealed record MedicineRequest(string Medicine, string Dosage, int Quantity, int? Days, string? Instructions);

/// <summary>A medicine the pharmacy stocks, offered while prescribing.</summary>
public sealed record StockedMedicineDto(int Id, string Name, string Unit, int CurrentStock);

/// <summary>A prescription in the pharmacy's queue. Says nothing about the diagnosis.</summary>
public sealed record PharmacyQueueItemDto(
    long VisitId, string PatientName, string PatientPhone, string DoctorName, DateTimeOffset PrescribedAt, int ItemsLeft);

public sealed record PharmacyPrescriptionDto(
    long VisitId, string PatientName, string PatientPhone, int? PatientAge, string? KnownAllergies,
    string DoctorName, DateTimeOffset PrescribedAt, IReadOnlyList<PrescriptionItemDto> Medicines);

public sealed record DispenseRequest(long PrescriptionItemId, int InventoryItemId, int Quantity);

public sealed record FrontDeskRowDto(
    long AppointmentId, long PatientId, string PatientName, string PatientPhone, string DoctorName,
    DateTimeOffset Start, DateTimeOffset End, AppointmentStatus Status, DateTimeOffset? CheckedInAt);

public sealed record PatientSearchResultDto(long PatientId, string Name, string Phone, DateTime? DateOfBirth);

public sealed record WalkInPatientRequest(
    string FullName, string Phone, string? Email, DateTime? DateOfBirth, string? Gender);

public sealed record TimeOffDto(long Id, DateOnly From, DateOnly To, string? Reason);

public sealed record AddTimeOffRequest(
    long ProviderId, DateOnly From, DateOnly To, string? Reason, bool CancelAppointments);

/// <summary>When <see cref="Added"/> is false, that many booked appointments stand in the way and nothing was changed.</summary>
public sealed record TimeOffResult(bool Added, int Appointments);

public sealed record AuditSearchRequest(
    DateOnly From, DateOnly To, string? Person = null, long? PatientId = null, string? Action = null, int Page = 1);

public sealed record AuditPageDto(IReadOnlyList<AuditEntryDto> Entries, int Total, int Page, int PageCount);

public sealed record AuditEntryDto(
    DateTimeOffset At, string ActorName, string ActorRole, string Action, string Subject, long SubjectId,
    string? PatientName, string? Details);
