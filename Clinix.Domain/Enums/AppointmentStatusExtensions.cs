namespace Clinix.Domain.Enums;

public static class AppointmentStatusExtensions
    {
    /// <summary>
    /// Statuses that still occupy a slot in a provider's calendar. Anything not
    /// listed here (cancelled, completed, rejected, no-show) frees the slot for
    /// rebooking. Kept in one place because both the conflict query and the
    /// unique index filter have to agree on it.
    /// </summary>
    public static readonly IReadOnlyList<AppointmentStatus> SlotBlocking = new[]
    {
        AppointmentStatus.Pending,
        AppointmentStatus.Confirmed,
        AppointmentStatus.Scheduled,
        AppointmentStatus.Rescheduled
    };

    public static bool BlocksSlot(this AppointmentStatus status)
        => SlotBlocking.Contains(status);
    }
