using Clinix.Application.Common;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;

namespace Clinix.Application.Services;

/// <summary>
/// The single answer to "when does this doctor work?".
///
/// Slot search, booking validation, delays and the admin calendar all ask here,
/// so a time that is offered can be booked and one that is not offered cannot.
/// </summary>
public sealed class ProviderAvailability
    {
    public static readonly TimeSpan SlotLength = TimeSpan.FromMinutes(30);

    private readonly IDoctorScheduleRepository _schedules;

    public ProviderAvailability(IDoctorScheduleRepository schedules) => _schedules = schedules;

    /// <summary>Loads the weekly pattern once so several days can be checked without more queries.</summary>
    public async Task<WorkingWeek> GetWeekAsync(Provider provider, CancellationToken ct = default)
        {
        var schedules = await _schedules.GetByProviderAsync(provider.Id, ct);

        if (schedules.Count == 0)
            {
            // No weekly pattern recorded: the provider's hours apply every day.
            var window = new WorkingHours(provider.WorkStartTime.TimeOfDay, provider.WorkEndTime.TimeOfDay);
            return new WorkingWeek(Enum.GetValues<DayOfWeek>().ToDictionary(d => d, _ => window));
            }

        // A weekday that is missing or marked unavailable is a day off.
        return new WorkingWeek(schedules
            .Where(s => s.IsAvailable && s.EndTime > s.StartTime)
            .GroupBy(s => s.DayOfWeek)
            .ToDictionary(g => g.Key, g => new WorkingHours(g.Min(s => s.StartTime), g.Max(s => s.EndTime))));
        }
    }

public sealed record WorkingHours(TimeSpan Start, TimeSpan End);

public sealed class WorkingWeek
    {
    private readonly IReadOnlyDictionary<DayOfWeek, WorkingHours> _days;

    public WorkingWeek(IReadOnlyDictionary<DayOfWeek, WorkingHours> days) => _days = days;

    /// <summary>The working window on a date, or null on a day off.</summary>
    public (DateTimeOffset Start, DateTimeOffset End)? WindowOn(DateOnly day)
        => _days.TryGetValue(day.DayOfWeek, out var hours)
            ? (ClinicTime.At(day, hours.Start), ClinicTime.At(day, hours.End))
            : null;

    public bool Covers(DateTimeOffset start, DateTimeOffset end)
        {
        var window = WindowOn(DateOnly.FromDateTime(start.LocalDateTime));
        return window is not null && start >= window.Value.Start && end <= window.Value.End;
        }
    }
