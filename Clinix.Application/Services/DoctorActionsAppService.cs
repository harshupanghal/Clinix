namespace Clinix.Application.Services;

using System.Data;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Clinix.Domain.ValueObjects;

public sealed class DoctorActionsAppService : IDoctorActionsAppService
    {
    /// <summary>How far ahead a displaced appointment may be moved before giving up.</summary>
    private const int MaxDaysToSpill = 30;

    private readonly IAppointmentRepository _appointments;
    private readonly IProviderRepository _providers;
    private readonly ProviderAvailability _availability;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;

    public DoctorActionsAppService(
        IAppointmentRepository appointments,
        IProviderRepository providers,
        ProviderAvailability availability,
        AccessGuard guard,
        IUnitOfWork uow,
        TimeProvider clock)
        {
        _appointments = appointments;
        _providers = providers;
        _availability = availability;
        _guard = guard;
        _uow = uow;
        _clock = clock;
        }

    public Task<bool> ApproveAsync(long appointmentId, CancellationToken ct = default)
        => ChangeAsync(appointmentId, a => a.Approve(), ct);

    public Task<bool> RejectAsync(long appointmentId, string? reason = null, CancellationToken ct = default)
        => ChangeAsync(appointmentId, a => a.Reject(reason), ct);

    public Task<bool> MarkNoShowAsync(long appointmentId, CancellationToken ct = default)
        => ChangeAsync(appointmentId, a => a.MarkNoShow(_clock.GetUtcNow()), ct);

    /// <summary>
    /// Pushes an appointment, and everything after it that day, back by
    /// <paramref name="delay"/>. Appointments that no longer fit before closing
    /// time move to the first free gap on a following working day.
    ///
    /// The whole cascade commits together: a half-shifted day would leave the
    /// doctor double-booked.
    /// </summary>
    public Task<bool> DelayCascadeAsync(long appointmentId, TimeSpan delay, CancellationToken ct = default)
        {
        if (delay <= TimeSpan.Zero || delay > TimeSpan.FromHours(8))
            throw new BusinessRuleException("The delay must be between 1 minute and 8 hours.");

        return _uow.ExecuteInTransactionAsync(async token =>
        {
            var target = await _appointments.GetByIdAsync(appointmentId, token);
            if (target is null) return false;

            await _guard.RequireProviderAsync(target.ProviderId, token);

            var provider = await _providers.GetByIdAsync(target.ProviderId, token)
                ?? throw new KeyNotFoundException("Provider not found.");
            var week = await _availability.GetWeekAsync(provider, token);

            var day = DateOnly.FromDateTime(target.When.Start.LocalDateTime);
            var horizon = Common.ClinicTime.At(day.AddDays(MaxDaysToSpill + 1), TimeSpan.Zero);

            // Range-lock the calendar first, so nobody can book into a gap we are about to use.
            await _appointments.GetBlockingConflictIdsWithLockAsync(
                provider.Id, target.When.Start, horizon, ct: token);

            var open = await _appointments.GetOpenFromAsync(provider.Id, target.When.Start, horizon, token);
            if (open.All(a => a.Id != target.Id))
                throw new BusinessRuleException("Only an open appointment can be delayed.");

            var moves = PlanMoves(open, day, delay, week);

            // Latest first, one statement at a time: each appointment moves into
            // space already vacated, so the unique (provider, start) index never
            // sees two of them on the same start time.
            foreach (var (appointment, range) in moves.OrderByDescending(m => m.Range.Start))
                {
                appointment.Reschedule(range);
                await _uow.SaveChangesAsync(token);
                }

            return true;
        }, IsolationLevel.Serializable, ct);
        }

    private static List<(Appointment Appointment, DateRange Range)> PlanMoves(
        List<Appointment> open, DateOnly day, TimeSpan delay, WorkingWeek week)
        {
        var today = open.Where(a => DateOnly.FromDateTime(a.When.Start.LocalDateTime) == day).ToList();
        var occupied = open.Except(today).Select(a => a.When).ToList();
        var closing = week.WindowOn(day)?.End;

        var moves = new List<(Appointment, DateRange)>();

        foreach (var appointment in today)
            {
            var shifted = new DateRange(appointment.When.Start + delay, appointment.When.End + delay);

            var range = closing is null || shifted.End <= closing
                ? shifted
                : FindGapAfter(day, appointment.When.Duration, occupied, week);

            occupied.Add(range);
            moves.Add((appointment, range));
            }

        return moves;
        }

    private static DateRange FindGapAfter(
        DateOnly day, TimeSpan duration, List<DateRange> occupied, WorkingWeek week)
        {
        for (var offset = 1; offset <= MaxDaysToSpill; offset++)
            {
            if (week.WindowOn(day.AddDays(offset)) is not { } window) continue;

            for (var start = window.Start; start + duration <= window.End; start += ProviderAvailability.SlotLength)
                {
                var candidate = new DateRange(start, start + duration);
                if (!occupied.Any(candidate.Overlaps)) return candidate;
                }
            }

        throw new BusinessRuleException(
            $"There is no free time in the next {MaxDaysToSpill} days for the displaced appointments.");
        }

    private Task<bool> ChangeAsync(long appointmentId, Action<Appointment> change, CancellationToken ct)
        => _uow.ExecuteInTransactionAsync(async token =>
        {
            var appointment = await _appointments.GetByIdAsync(appointmentId, token);
            if (appointment is null) return false;

            await _guard.RequireProviderAsync(appointment.ProviderId, token);
            change(appointment);
            return true;
        }, ct: ct);
    }
