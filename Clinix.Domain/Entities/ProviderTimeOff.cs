using Clinix.Domain.Abstractions;
using Clinix.Domain.Exceptions;

namespace Clinix.Domain.Entities;

/// <summary>Whole days on which a doctor takes no appointments, both ends included.</summary>
public sealed class ProviderTimeOff : Entity
    {
    public const int MaxDays = 180;

    public long ProviderId { get; private set; }
    public DateOnly From { get; private set; }
    public DateOnly To { get; private set; }

    /// <summary>For the clinic's own use. Never shown or sent to patients.</summary>
    public string? Reason { get; private set; }

    private ProviderTimeOff() { }

    public static ProviderTimeOff Create(long providerId, DateOnly from, DateOnly to, string? reason, DateOnly today)
        {
        if (to < from) throw new DomainRuleException("The last day must be on or after the first day.");
        if (from < today) throw new DomainRuleException("Time off cannot start in the past.");
        if (to.DayNumber - from.DayNumber >= MaxDays) throw new DomainRuleException($"Time off cannot be longer than {MaxDays} days.");

        return new()
            {
            ProviderId = providerId, From = from, To = to,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()
            };
        }

    public bool Covers(DateOnly day) => day >= From && day <= To;
    }
