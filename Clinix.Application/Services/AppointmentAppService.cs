namespace Clinix.Application.Services;

using System.Data;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Mappers;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Clinix.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

/// <summary>
/// Raised when a requested slot is already taken. Distinct from a generic
/// failure so callers can tell "try another time" apart from "something broke".
/// </summary>
public sealed class SlotUnavailableException : Exception
    {
    public SlotUnavailableException(string message) : base(message) { }
    }

public sealed class AppointmentAppService : IAppointmentAppService
    {
    private readonly IAppointmentRepository _appointments;
    private readonly IUnitOfWork _uow;
    private readonly ILogger<AppointmentAppService> _logger;

    public AppointmentAppService(
        IAppointmentRepository appointments,
        IUnitOfWork uow,
        ILogger<AppointmentAppService> logger)
        {
        _appointments = appointments;
        _uow = uow;
        _logger = logger;
        }

    /// <summary>
    /// Books an appointment, guaranteeing a provider is never double-booked.
    ///
    /// The check-then-insert runs in one serializable transaction, and the
    /// conflict read takes a range lock (UPDLOCK, HOLDLOCK) over the provider's
    /// slots. A second concurrent booking for the same window blocks on that
    /// lock, then sees the now-committed appointment and fails cleanly rather
    /// than inserting alongside it.
    ///
    /// A unique filtered index on (ProviderId, Start) for slot-blocking statuses
    /// backs this up at the storage layer, so the invariant survives even if
    /// some future caller bypasses this method.
    /// </summary>
    public async Task<AppointmentDto> ScheduleAsync(ScheduleAppointmentRequest request, CancellationToken ct = default)
        {
        if (request.End <= request.Start)
            throw new ArgumentException("End must be after Start.", nameof(request));

        var newRange = new DateRange(request.Start, request.End);

        var appt = await _uow.ExecuteInTransactionAsync(async token =>
        {
            var conflicts = await _appointments.GetBlockingConflictIdsWithLockAsync(
                request.ProviderId, request.Start, request.End, excludeAppointmentId: null, token);

            if (conflicts.Count > 0)
                throw new SlotUnavailableException("Provider has a conflicting appointment.");

            var created = Appointment.Schedule(
                request.PatientId, request.ProviderId, request.Type, newRange, request.Notes);

            await _appointments.AddAsync(created, token);

            // Flush so the identity value exists, then raise the event. The
            // interceptor turns it into an outbox row on the commit below, which
            // is still inside this transaction - so the appointment and its
            // notification either both land or neither does.
            await _uow.SaveChangesAsync(token);
            created.RaiseScheduledEvent();

            return created;
        }, IsolationLevel.Serializable, ct);

        _logger.LogInformation(
            "Appointment {AppointmentId} scheduled for provider {ProviderId}", appt.Id, appt.ProviderId);

        return appt.ToDto();
        }

    public async Task<AppointmentDto> RescheduleAsync(RescheduleAppointmentRequest request, CancellationToken ct = default)
        {
        if (request.NewEnd <= request.NewStart)
            throw new ArgumentException("End must be after Start.", nameof(request));

        var newRange = new DateRange(request.NewStart, request.NewEnd);

        var appt = await _uow.ExecuteInTransactionAsync(async token =>
        {
            var existing = await _appointments.GetByIdAsync(request.AppointmentId, token)
                ?? throw new KeyNotFoundException("Appointment not found.");

            var conflicts = await _appointments.GetBlockingConflictIdsWithLockAsync(
                existing.ProviderId, request.NewStart, request.NewEnd, existing.Id, token);

            if (conflicts.Count > 0)
                throw new SlotUnavailableException("Provider has a conflicting appointment.");

            existing.Reschedule(newRange);
            await _appointments.UpdateAsync(existing, token);

            return existing;
        }, IsolationLevel.Serializable, ct);

        return appt.ToDto();
        }

    public async Task<bool> CancelAsync(CancelAppointmentRequest request, CancellationToken ct = default)
        {
        var appt = await _appointments.GetByIdAsync(request.AppointmentId, ct);
        if (appt is null) return false;

        appt.Cancel(request.Reason);
        await _appointments.UpdateAsync(appt, ct);
        await _uow.CommitAsync(ct);

        return true;
        }

    public async Task<bool> CompleteAsync(CompleteAppointmentRequest request, CancellationToken ct = default)
        {
        var completed = await _uow.ExecuteInTransactionAsync(async token =>
        {
            var appt = await _appointments.GetByIdAsync(request.AppointmentId, token);
            if (appt is null) return false;

            appt.Complete();

            var followUp = appt.CreateFollowUp(
                DateTimeOffset.UtcNow.AddHours(48), "Automatic follow-up after visit");

            await _appointments.UpdateAsync(appt, token);

            // Flush so the follow-up has an identity before its event is raised;
            // the outbox row is written by the commit that closes this transaction.
            await _uow.SaveChangesAsync(token);
            followUp.RaiseCreatedEvent();

            return true;
        }, IsolationLevel.ReadCommitted, ct);

        return completed;
        }

    public async Task<List<AppointmentSummaryDto>> GetByProviderAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        => (await _appointments.GetByProviderAsync(providerId, from, to, ct)).Select(a => a.ToSummaryDto()).ToList();

    public async Task<List<AppointmentSummaryDto>> GetByPatientAsync(long patientId, CancellationToken ct = default)
        => (await _appointments.GetByPatientAsync(patientId, ct)).Select(a => a.ToSummaryDto()).ToList();

    public async Task<AppointmentDto?> GetByIdAsync(long id, CancellationToken ct = default)
        => (await _appointments.GetByIdAsync(id, ct))?.ToDto();
    }
