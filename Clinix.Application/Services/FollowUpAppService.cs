namespace Clinix.Application.Services;

using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Mappers;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Microsoft.Extensions.Logging;

public sealed class FollowUpAppService : IFollowUpAppService
    {
    private readonly IAppointmentRepository _appointments;
    private readonly IFollowUpRepository _followUps;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;
    private readonly ILogger<FollowUpAppService> _logger;

    public FollowUpAppService(
        IAppointmentRepository appointments,
        IFollowUpRepository followUps,
        AccessGuard guard,
        IUnitOfWork uow,
        TimeProvider clock,
        ILogger<FollowUpAppService> logger)
        {
        _appointments = appointments;
        _followUps = followUps;
        _guard = guard;
        _uow = uow;
        _clock = clock;
        _logger = logger;
        }

    public async Task<FollowUpDto> CreateAsync(CreateFollowUpRequest request, CancellationToken ct = default)
        {
        if (request.DueBy <= _clock.GetUtcNow())
            throw new BusinessRuleException("The follow-up date must be in the future.");
        if (request.Reason?.Length > 500)
            throw new BusinessRuleException("The reason cannot be longer than 500 characters.");

        var followUp = await _uow.ExecuteInTransactionAsync(async token =>
        {
            var appointment = await _appointments.GetByIdAsync(request.AppointmentId, token)
                ?? throw new KeyNotFoundException("Appointment not found.");

            await _guard.RequireProviderAsync(appointment.ProviderId, token);

            var created = appointment.CreateFollowUp(request.DueBy, request.Reason?.Trim());

            // Flush so the follow-up has an identity, then raise the event. The
            // outbox row is written by the commit closing this transaction, so
            // the follow-up and its notification are atomic.
            await _uow.SaveChangesAsync(token);
            created.RaiseCreatedEvent();

            return created;
        }, ct: ct);

        _logger.LogInformation("Follow-up {FollowUpId} created", followUp.Id);

        return followUp.ToDto();
        }

    public Task<bool> CompleteAsync(CompleteFollowUpRequest request, CancellationToken ct = default)
        => ChangeAsync(request.FollowUpId, f => f.Complete(request.Notes), ct);

    public Task<bool> CancelAsync(CancelFollowUpRequest request, CancellationToken ct = default)
        => ChangeAsync(request.FollowUpId, f => f.Cancel(request.Notes), ct);

    public async Task<List<FollowUpDto>> GetByAppointmentAsync(long appointmentId, CancellationToken ct = default)
        {
        var appointment = await _appointments.GetForDisplayAsync(appointmentId, ct);
        if (appointment is null) return [];

        await _guard.RequireAppointmentPartyAsync(appointment, ct);
        return (await _followUps.GetByAppointmentAsync(appointmentId, ct)).Select(f => f.ToDto()).ToList();
        }

    public async Task<FollowUpDto?> GetByIdAsync(long id, CancellationToken ct = default)
        {
        var followUp = await _followUps.GetByIdAsync(id, ct);
        if (followUp is null) return null;

        var appointment = await _appointments.GetForDisplayAsync(followUp.AppointmentId, ct);
        if (appointment is null) return null;

        await _guard.RequireAppointmentPartyAsync(appointment, ct);
        return followUp.ToDto();
        }

    private Task<bool> ChangeAsync(long followUpId, Action<FollowUp> change, CancellationToken ct)
        => _uow.ExecuteInTransactionAsync(async token =>
        {
            var followUp = await _followUps.GetByIdAsync(followUpId, token);
            if (followUp is null) return false;

            var appointment = await _appointments.GetForDisplayAsync(followUp.AppointmentId, token);
            if (appointment is null) return false;

            await _guard.RequireProviderAsync(appointment.ProviderId, token);
            change(followUp);
            return true;
        }, ct: ct);
    }
