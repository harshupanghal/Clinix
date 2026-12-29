namespace Clinix.Application.Common;

/// <summary>
/// Converts clinic wall-clock times to instants.
///
/// The process time zone is the clinic's time zone (set TZ in the container).
/// The offset is looked up for the date in question rather than taken from
/// "now", so bookings made across a daylight-saving change land on the right hour.
/// </summary>
public static class ClinicTime
    {
    public static DateTimeOffset At(DateTime wallClock)
        {
        var local = DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

    public static DateTimeOffset At(DateOnly day, TimeSpan timeOfDay)
        => At(day.ToDateTime(TimeOnly.MinValue).Add(timeOfDay));
    }
