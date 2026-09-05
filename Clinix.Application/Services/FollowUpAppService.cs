namespace Clinix.Application.Services;

using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Mappers;
using Clinix.Domain.Interfaces;
using Microsoft.Extensions.Logging;

public sealed class FollowUpAppService : IFollowUpAppService
    {
    private readonly IAppointmentRepository _appointments;
    private readonly IFollowUpRepository _followUps;
    private readonly IUnitOfWork _uow;
    private readonly ILogger<FollowUpAppService> _logger;

    public FollowUpAppService(
        IAppointmentRepository appointments,
        IFollowUpRepository followUps,
        IUnitOfWork uow,
        ILogger<FollowUpAppService> logger)
        {
        _appointments = appointments;
        _followUps = followUps;
        _uow = uow;
        _logger = logger;
        }

    public async Task<FollowUpDto> CreateAsync(CreateFollowUpRequest request, CancellationToken ct = default)
        {
        var followUp = await _uow.ExecuteInTransactionAsync(async token =>
        {
            var appt = await _appointments.GetByIdAsync(request.AppointmentId, token)
                ?? throw new KeyNotFoundException("Appointment not found.");

            var fu = appt.CreateFollowUp(request.DueBy, request.Reason);
            await _followUps.AddAsync(fu, token);

            // Flush so the follow-up has an identity, then raise the event. The
            // outbox row is written by the commit closing this transaction, so
            // the follow-up and its notification are atomic.
            await _uow.SaveChangesAsync(token);
            fu.RaiseCreatedEvent();

            return fu;
        }, ct: ct);

        _logger.LogInformation("Follow-up {FollowUpId} created", followUp.Id);

        return followUp.ToDto();
        }

    public async Task<bool> CompleteAsync(CompleteFollowUpRequest request, CancellationToken ct = default)
        {
        var fu = await _followUps.GetByIdAsync(request.FollowUpId, ct);
        if (fu is null) return false;

        fu.Complete(request.Notes);
        await _followUps.UpdateAsync(fu, ct);
        await _uow.CommitAsync(ct);

        return true;
        }

    public async Task<bool> CancelAsync(CancelFollowUpRequest request, CancellationToken ct = default)
        {
        var fu = await _followUps.GetByIdAsync(request.FollowUpId, ct);
        if (fu is null) return false;

        fu.Cancel(request.Notes);
        await _followUps.UpdateAsync(fu, ct);
        await _uow.CommitAsync(ct);

        return true;
        }

    public async Task<List<FollowUpDto>> GetByAppointmentAsync(long appointmentId, CancellationToken ct = default)
        => (await _followUps.GetByAppointmentAsync(appointmentId, ct)).Select(f => f.ToDto()).ToList();

    public async Task<FollowUpDto?> GetByIdAsync(long id, CancellationToken ct = default)
        => (await _followUps.GetByIdAsync(id, ct))?.ToDto();
    }
