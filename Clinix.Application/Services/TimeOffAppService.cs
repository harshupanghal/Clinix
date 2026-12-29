using System.Data;
using Clinix.Application.Common;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;

namespace Clinix.Application.Services;

public sealed class TimeOffAppService : ITimeOffAppService
    {
    // What patients are told. The doctor's own reason is private.
    private const string CancellationReason = "The doctor is not available on this day. Please book another time.";

    private readonly ITimeOffRepository _timeOff;
    private readonly IAppointmentRepository _appointments;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;

    public TimeOffAppService(
        ITimeOffRepository timeOff, IAppointmentRepository appointments, AccessGuard guard, IUnitOfWork uow, TimeProvider clock)
        {
        _timeOff = timeOff;
        _appointments = appointments;
        _guard = guard;
        _uow = uow;
        _clock = clock;
        }

    public async Task<List<TimeOffDto>> GetAsync(long providerId, CancellationToken ct = default)
        {
        await _guard.RequireProviderAsync(providerId, ct);

        return (await _timeOff.GetFromAsync(providerId, Today(), ct))
            .Select(t => new TimeOffDto(t.Id, t.From, t.To, t.Reason))
            .ToList();
        }

    /// <summary>
    /// Closes the calendar for whole days. If patients are already booked then,
    /// nothing changes until the caller agrees to cancel those appointments.
    /// The patients are notified by the same transaction that cancels them.
    /// </summary>
    public async Task<TimeOffResult> AddAsync(AddTimeOffRequest request, CancellationToken ct = default)
        {
        await _guard.RequireProviderAsync(request.ProviderId, ct);

        if (request.Reason?.Length > 200)
            throw new BusinessRuleException("The reason cannot be longer than 200 characters.");

        return await _uow.ExecuteInTransactionAsync(async token =>
        {
            var timeOff = ProviderTimeOff.Create(request.ProviderId, request.From, request.To, request.Reason, Today());

            var start = ClinicTime.At(request.From, TimeSpan.Zero);
            var end = ClinicTime.At(request.To.AddDays(1), TimeSpan.Zero);

            // The lock booking takes too. A booking already under way finishes
            // first and is counted below; a later one sees the time off.
            await _appointments.GetBlockingConflictIdsWithLockAsync(request.ProviderId, start, end, ct: token);

            if ((await _timeOff.GetFromAsync(request.ProviderId, request.From, token)).Any(t => t.From <= request.To))
                throw new BusinessRuleException("These days overlap with time off that is already recorded.");

            var now = _clock.GetUtcNow();
            var booked = await _appointments.GetOpenFromAsync(
                request.ProviderId, start > now ? start : now, end, token);

            if (booked.Count > 0 && !request.CancelAppointments) return new TimeOffResult(false, booked.Count);

            foreach (var appointment in booked) appointment.Cancel(CancellationReason);
            _timeOff.Add(timeOff);

            return new TimeOffResult(true, booked.Count);
        }, IsolationLevel.Serializable, ct);
        }

    public Task RemoveAsync(long timeOffId, CancellationToken ct = default)
        => _uow.ExecuteInTransactionAsync(async token =>
        {
            var timeOff = await _timeOff.GetByIdAsync(timeOffId, token);
            if (timeOff is null) return false;

            await _guard.RequireProviderAsync(timeOff.ProviderId, token);
            _timeOff.Remove(timeOff);
            return true;
        }, ct: ct);

    private DateOnly Today() => DateOnly.FromDateTime(_clock.GetLocalNow().DateTime);
    }
