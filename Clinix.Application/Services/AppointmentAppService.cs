namespace Clinix.Application.Services;

using System.Data;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Mappers;
using Clinix.Application.Security;
using Clinix.Domain.Entities;
using Clinix.Domain.Interfaces;
using Clinix.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Raised when a requested slot is already taken. Distinct from a generic
/// failure so callers can tell "try another time" apart from "something broke".
/// </summary>
public sealed class SlotUnavailableException : Exception
    {
    public SlotUnavailableException(string message) : base(message) { }
    }

/// <summary>The request breaks a business rule. The message is safe to show.</summary>
public sealed class BusinessRuleException : Exception
    {
    public BusinessRuleException(string message) : base(message) { }
    }

public sealed class AppointmentAppService : IAppointmentAppService
    {
    public static readonly TimeSpan MaxDuration = TimeSpan.FromHours(4);
    private const int MaxNotesLength = 1000;
    private const int MaxReasonLength = 500;

    private const string SlotTaken = "That time has just been taken. Please choose another slot.";

    private readonly IAppointmentRepository _appointments;
    private readonly IProviderRepository _providers;
    private readonly ProviderAvailability _availability;
    private readonly ITimeOffRepository _timeOff;
    private readonly AccessGuard _guard;
    private readonly IAccessLog _accessLog;
    private readonly IUnitOfWork _uow;
    private readonly TimeProvider _clock;
    private readonly ILogger<AppointmentAppService> _logger;

    public AppointmentAppService(
        IAppointmentRepository appointments,
        IProviderRepository providers,
        ProviderAvailability availability,
        ITimeOffRepository timeOff,
        AccessGuard guard,
        IAccessLog accessLog,
        IUnitOfWork uow,
        TimeProvider clock,
        ILogger<AppointmentAppService> logger)
        {
        _appointments = appointments;
        _providers = providers;
        _availability = availability;
        _timeOff = timeOff;
        _guard = guard;
        _accessLog = accessLog;
        _uow = uow;
        _clock = clock;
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
        await _guard.RequirePatientOrFrontDeskAsync(request.PatientId, ct);

        if (request.Notes?.Length > MaxNotesLength)
            throw new BusinessRuleException($"Notes cannot be longer than {MaxNotesLength} characters.");

        await EnsureBookableAsync(request.ProviderId, request.Start, request.End, ct);

        var range = new DateRange(request.Start, request.End);

        var appointment = await RunSlotTransactionAsync(async token =>
        {
            await EnsureSlotFreeAsync(request.ProviderId, range, excludeAppointmentId: null, token);

            var created = Appointment.Schedule(
                request.PatientId, request.ProviderId, request.Type, range, request.Notes?.Trim());

            await _appointments.AddAsync(created, token);

            // Flush so the identity value exists, then raise the event. The
            // interceptor turns it into an outbox row on the commit below, which
            // is still inside this transaction - so the appointment and its
            // notification either both land or neither does.
            await _uow.SaveChangesAsync(token);
            created.RaiseScheduledEvent();

            return created;
        }, ct);

        _logger.LogInformation(
            "Appointment {AppointmentId} scheduled for provider {ProviderId}",
            appointment.Id, appointment.ProviderId);

        return appointment.ToDto();
        }

    public async Task<AppointmentDto> RescheduleAsync(RescheduleAppointmentRequest request, CancellationToken ct = default)
        {
        var current = await _appointments.GetForDisplayAsync(request.AppointmentId, ct)
            ?? throw new KeyNotFoundException("Appointment not found.");

        await _guard.RequireAppointmentPartyOrFrontDeskAsync(current, ct);
        await EnsureBookableAsync(current.ProviderId, request.NewStart, request.NewEnd, ct);

        var range = new DateRange(request.NewStart, request.NewEnd);

        var moved = await RunSlotTransactionAsync(async token =>
        {
            var existing = await _appointments.GetByIdAsync(request.AppointmentId, token)
                ?? throw new KeyNotFoundException("Appointment not found.");

            await EnsureSlotFreeAsync(existing.ProviderId, range, existing.Id, token);

            existing.Reschedule(range);
            return existing;
        }, ct);

        return moved.ToDto();
        }

    public Task<bool> CancelAsync(CancelAppointmentRequest request, CancellationToken ct = default)
        {
        if (request.Reason?.Length > MaxReasonLength)
            throw new BusinessRuleException($"The reason cannot be longer than {MaxReasonLength} characters.");

        return _uow.ExecuteInTransactionAsync(async token =>
        {
            var appointment = await _appointments.GetByIdAsync(request.AppointmentId, token);
            if (appointment is null) return false;

            await _guard.RequireAppointmentPartyOrFrontDeskAsync(appointment, token);
            appointment.Cancel(request.Reason?.Trim());
            return true;
        }, ct: ct);
        }

    /// <summary>
    /// Completes a visit and opens its follow-up. Returns false, creating
    /// nothing, if the appointment is missing or no longer open.
    /// </summary>
    public Task<bool> CompleteAsync(CompleteAppointmentRequest request, CancellationToken ct = default)
        => _uow.ExecuteInTransactionAsync(async token =>
        {
            var appointment = await _appointments.GetByIdAsync(request.AppointmentId, token);
            if (appointment is null) return false;

            await _guard.RequireProviderAsync(appointment.ProviderId, token);
            if (!appointment.Complete()) return false;

            var followUp = appointment.CreateFollowUp(
                _clock.GetUtcNow().AddHours(48), "Automatic follow-up after visit");

            // Flush so the follow-up has an identity before its event is raised;
            // the outbox row is written by the commit that closes this transaction.
            await _uow.SaveChangesAsync(token);
            followUp.RaiseCreatedEvent();

            return true;
        }, ct: ct);

    public async Task<List<AppointmentSummaryDto>> GetByProviderAsync(long providerId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
        {
        await _guard.RequireProviderAsync(providerId, ct);
        return (await _appointments.GetByProviderAsync(providerId, from, to, ct)).Select(a => a.ToSummaryDto()).ToList();
        }

    public async Task<List<AppointmentSummaryDto>> GetByPatientAsync(long patientId, CancellationToken ct = default)
        {
        await _guard.RequirePatientOrFrontDeskAsync(patientId, ct);
        return (await _appointments.GetByPatientAsync(patientId, ct)).Select(a => a.ToSummaryDto()).ToList();
        }

    public async Task<AppointmentDto?> GetByIdAsync(long id, CancellationToken ct = default)
        {
        var appointment = await _appointments.GetForDisplayAsync(id, ct);
        if (appointment is null) return null;

        var actor = await _guard.RequireAppointmentPartyOrFrontDeskAsync(appointment, ct);
        await _accessLog.ViewedAsync(actor, "Appointment", appointment.Id, appointment.PatientId, ct);
        return appointment.ToDto();
        }

    private async Task EnsureBookableAsync(
        long providerId, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
        {
        if (end <= start)
            throw new BusinessRuleException("The end time must be after the start time.");
        if (end - start > MaxDuration)
            throw new BusinessRuleException($"An appointment cannot be longer than {MaxDuration.TotalHours:0} hours.");
        if (start <= _clock.GetUtcNow())
            throw new BusinessRuleException("Please choose a time in the future.");

        var provider = await _providers.GetByIdAsync(providerId, ct)
            ?? throw new BusinessRuleException("That doctor could not be found.");

        if (!await _providers.IsBookableAsync(providerId, ct))
            throw new BusinessRuleException("That doctor is no longer taking appointments.");

        var week = await _availability.GetWeekAsync(provider, ct);
        if (!week.Covers(start, end))
            throw new BusinessRuleException("That time is outside the doctor's working hours.");
        }

    private async Task EnsureSlotFreeAsync(
        long providerId, DateRange range, long? excludeAppointmentId, CancellationToken ct)
        {
        var conflicts = await _appointments.GetBlockingConflictIdsWithLockAsync(
            providerId, range.Start, range.End, excludeAppointmentId, ct);

        if (conflicts.Count > 0) throw new SlotUnavailableException(SlotTaken);

        // Checked again now that the calendar is locked: the doctor may have
        // recorded time off since the availability was read.
        var day = DateOnly.FromDateTime(range.Start.LocalDateTime);
        if ((await _timeOff.GetFromAsync(providerId, day, ct)).Any(t => t.Covers(day)))
            throw new SlotUnavailableException("The doctor is not available on that day. Please choose another one.");
        }

    private async Task<Appointment> RunSlotTransactionAsync(
        Func<CancellationToken, Task<Appointment>> operation, CancellationToken ct)
        {
        try
            {
            return await _uow.ExecuteInTransactionAsync(operation, IsolationLevel.Serializable, ct);
            }
        catch (DbUpdateConcurrencyException)
            {
            throw new SlotUnavailableException("This appointment was changed by someone else. Reload and try again.");
            }
        catch (UniqueConstraintException)
            {
            // The storage-level backstop fired: someone else holds this start time.
            throw new SlotUnavailableException(SlotTaken);
            }
        }
    }
