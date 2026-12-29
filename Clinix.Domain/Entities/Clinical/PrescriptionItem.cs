using Clinix.Domain.Abstractions;
using Clinix.Domain.Exceptions;

namespace Clinix.Domain.Entities.Clinical;

/// <summary>One medicine on a prescription, and how much of it the pharmacy has handed out.</summary>
public sealed class PrescriptionItem : Entity
    {
    public const int MaxQuantity = 1000;

    public long VisitRecordId { get; private set; }
    public VisitRecord? VisitRecord { get; private set; }

    public string Medicine { get; private set; } = null!;
    public string Dosage { get; private set; } = null!;
    public string? Instructions { get; private set; }
    public int? Days { get; private set; }
    public int Quantity { get; private set; }

    public int DispensedQuantity { get; private set; }
    public DateTimeOffset? LastDispensedAt { get; private set; }
    public string? DispensedBy { get; private set; }

    /// <summary>The pharmacy will not supply the rest, for example because it is out of stock.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>Optimistic concurrency token, so two chemists cannot both hand out the same medicine.</summary>
    public byte[] RowVersion { get; private set; } = [];

    public int Remaining => IsClosed ? 0 : Quantity - DispensedQuantity;

    private PrescriptionItem() { }

    public static PrescriptionItem Create(string medicine, string dosage, int quantity, int? days, string? instructions)
        {
        if (string.IsNullOrWhiteSpace(medicine)) throw new DomainRuleException("Enter the name of each medicine.");
        if (string.IsNullOrWhiteSpace(dosage)) throw new DomainRuleException($"Enter how to take {medicine.Trim()}.");
        if (quantity is < 1 or > MaxQuantity)
            throw new DomainRuleException($"The quantity of {medicine.Trim()} must be between 1 and {MaxQuantity}.");
        if (days is < 1 or > 365)
            throw new DomainRuleException($"The number of days for {medicine.Trim()} must be between 1 and 365.");

        return new()
            {
            Medicine = medicine.Trim(),
            Dosage = dosage.Trim(),
            Quantity = quantity,
            Days = days,
            Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions.Trim()
            };
        }

    public void Dispense(int quantity, string by, DateTimeOffset now)
        {
        if (quantity < 1) throw new DomainRuleException("Quantity must be at least 1.");
        if (quantity > Remaining) throw new DomainRuleException($"Only {Remaining} of {Medicine} is still to be handed out.");

        DispensedQuantity += quantity;
        LastDispensedAt = now;
        DispensedBy = by;
        }

    public void Close(string by)
        {
        if (Remaining == 0) throw new DomainRuleException("There is nothing left to hand out.");
        IsClosed = true;
        DispensedBy = by;
        }
    }
