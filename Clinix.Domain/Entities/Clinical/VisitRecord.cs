using Clinix.Domain.Abstractions;
using Clinix.Domain.Exceptions;

namespace Clinix.Domain.Entities.Clinical;

/// <summary>What the doctor found and prescribed at one appointment.</summary>
public sealed class VisitRecord : Entity
    {
    /// <summary>
    /// After this the record is part of the patient's history. Corrections are
    /// added below it instead of replacing what someone may have acted on.
    /// </summary>
    public static readonly TimeSpan EditWindow = TimeSpan.FromHours(24);

    public long AppointmentId { get; private set; }
    public long PatientId { get; private set; }
    public long ProviderId { get; private set; }

    public Appointment? Appointment { get; private set; }

    public string? Complaint { get; private set; }
    public string Diagnosis { get; private set; } = null!;
    public string? Advice { get; private set; }
    public VitalSigns Vitals { get; private set; } = VitalSigns.None;

    /// <summary>Later corrections, oldest first, one per line with its date.</summary>
    public string? Addenda { get; private set; }

    /// <summary>When it was issued: the last save before the visit was completed, or the first one after.</summary>
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public List<PrescriptionItem> Medicines { get; private set; } = [];

    /// <summary>Optimistic concurrency token; EF throws DbUpdateConcurrencyException on a lost update.</summary>
    public byte[] RowVersion { get; private set; } = [];

    private VisitRecord() { }

    public static VisitRecord For(Appointment appointment, DateTimeOffset now)
        => new()
            {
            AppointmentId = appointment.Id,
            PatientId = appointment.PatientId,
            ProviderId = appointment.ProviderId,
            CreatedAt = now
            };

    /// <summary>A draft can always be changed. The clock starts when the visit is completed.</summary>
    public bool IsEditable(DateTimeOffset now, bool isDraft) => isDraft || now < CreatedAt + EditWindow;

    /// <summary>The pharmacy has acted on the prescription, so it can no longer change under them.</summary>
    public bool MedicinesLocked => Medicines.Any(m => m.DispensedQuantity > 0 || m.IsClosed);

    public void Write(string diagnosis, string? complaint, string? advice, VitalSigns vitals,
        DateTimeOffset now, bool isDraft)
        {
        if (!IsEditable(now, isDraft))
            throw new DomainRuleException("This record is locked. Add a correction to it instead.");
        if (string.IsNullOrWhiteSpace(diagnosis))
            throw new DomainRuleException("Enter a diagnosis.");

        Diagnosis = diagnosis.Trim();
        Complaint = Clean(complaint);
        Advice = Clean(advice);
        Vitals = vitals;
        UpdatedAt = now;
        if (isDraft) CreatedAt = now;
        }

    public void Prescribe(IReadOnlyList<PrescriptionItem> medicines)
        {
        if (MedicinesLocked)
            throw new DomainRuleException("The pharmacy has already handled this prescription, so it can no longer change.");

        Medicines.Clear();
        Medicines.AddRange(medicines);
        }

    public void AddCorrection(string text, string author, DateTimeOffset now)
        {
        if (string.IsNullOrWhiteSpace(text)) throw new DomainRuleException("Enter the correction.");

        var line = $"{now.LocalDateTime:dd MMM yyyy, HH:mm} ({author}): {text.Trim()}";
        Addenda = Addenda is null ? line : $"{Addenda}\n{line}";
        UpdatedAt = now;
        }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

/// <summary>Measurements at the visit. Each is optional; those given must be possible for a living person.</summary>
public sealed record VitalSigns(decimal? TemperatureC, int? Systolic, int? Diastolic, int? Pulse, decimal? WeightKg)
    {
    public static VitalSigns None => new(null, null, null, null, null);

    public static VitalSigns Create(decimal? temperatureC, int? systolic, int? diastolic, int? pulse, decimal? weightKg)
        {
        Check(temperatureC, 25, 45, "Temperature must be between 25 and 45 °C.");
        Check(systolic, 40, 300, "The upper blood pressure must be between 40 and 300.");
        Check(diastolic, 20, 200, "The lower blood pressure must be between 20 and 200.");
        Check(pulse, 20, 300, "Pulse must be between 20 and 300.");
        Check(weightKg, 0.3m, 500, "Weight must be between 0.3 and 500 kg.");

        if (systolic is null != diastolic is null)
            throw new DomainRuleException("Enter both blood pressure values, or neither.");
        if (systolic <= diastolic)
            throw new DomainRuleException("The upper blood pressure must be higher than the lower one.");

        return new(temperatureC, systolic, diastolic, pulse, weightKg);
        }

    private static void Check(decimal? value, decimal min, decimal max, string message)
        {
        if (value < min || value > max) throw new DomainRuleException(message);
        }
    }
