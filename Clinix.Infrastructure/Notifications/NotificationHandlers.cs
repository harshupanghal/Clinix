using Clinix.Application.Interfaces;
using Clinix.Application.Options;
using Clinix.Domain.Entities;
using Clinix.Domain.Enums;
using Clinix.Domain.Events;
using Clinix.Domain.Interfaces;
using Clinix.Infrastructure.Contacts;
using Microsoft.Extensions.Options;
using static Clinix.Infrastructure.Notifications.NotificationTemplates;

namespace Clinix.Infrastructure.Notifications;

/// <summary>
/// Turns outbox events into email and SMS.
///
/// Each delivery is recorded on the outbox message as it succeeds, so when one
/// channel fails the retry skips the ones that already got through. Handlers
/// never commit: the relay saves the message together with whatever they changed.
/// </summary>
public sealed class NotificationHandlers
    {
    private readonly IAppointmentRepository _appointments;
    private readonly IFollowUpRepository _followUps;
    private readonly DbContactProvider _contacts;
    private readonly INotificationSender _sender;
    private readonly IOptionsMonitor<NotificationsOptions> _options;

    public NotificationHandlers(
        IAppointmentRepository appointments,
        IFollowUpRepository followUps,
        DbContactProvider contacts,
        INotificationSender sender,
        IOptionsMonitor<NotificationsOptions> options)
        {
        _appointments = appointments;
        _followUps = followUps;
        _contacts = contacts;
        _sender = sender;
        _options = options;
        }

    public Task HandleAppointmentScheduledAsync(AppointmentScheduled evt, OutboxMessage message, CancellationToken ct)
        => NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentScheduled_Patient(v.Patient, v.Doctor, v.Start, v.End),
            v => AppointmentScheduled_SMS_Patient(v.Patient, v.Doctor, v.Start),
            v => AppointmentScheduled_Doctor(v.Doctor, v.Patient, v.Start, v.End, v.Type),
            v => AppointmentScheduled_SMS_Doctor(v.Doctor, v.Patient, v.Start));

    public Task HandleAppointmentRescheduledAsync(AppointmentRescheduled evt, OutboxMessage message, CancellationToken ct)
        {
        var previous = evt.PreviousStart.ToLocalTime();
        var next = evt.NewStart.ToLocalTime();

        // The end is derived from this event's own start. The appointment may
        // have been moved again since, and its current end would not match.
        return NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentRescheduled_Patient(v.Patient, v.Doctor, previous, next, next + (v.End - v.Start)),
            v => AppointmentRescheduled_SMS_Patient(v.Patient, v.Doctor, next),
            v => AppointmentRescheduled_Doctor(v.Doctor, v.Patient, previous, next, next + (v.End - v.Start)),
            v => AppointmentRescheduled_SMS_Doctor(v.Patient, next));
        }

    public Task HandleAppointmentCancelledAsync(AppointmentCancelled evt, OutboxMessage message, CancellationToken ct)
        => NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentCancelled_Patient(v.Patient, v.Doctor, v.Start, evt.Reason),
            v => AppointmentCancelled_SMS_Patient(v.Patient, v.Start),
            v => AppointmentCancelled_Doctor(v.Doctor, v.Patient, v.Start),
            v => AppointmentCancelled_SMS_Doctor(v.Patient, v.Start));

    public Task HandleAppointmentCompletedAsync(AppointmentCompleted evt, OutboxMessage message, CancellationToken ct)
        => NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentCompleted_Patient(v.Patient, v.Doctor, evt.OccurredOn.ToLocalTime()),
            v => AppointmentCompleted_SMS_Patient(v.Patient, v.Doctor),
            v => AppointmentCompleted_Doctor(v.Doctor, v.Patient, evt.OccurredOn.ToLocalTime()),
            v => AppointmentCompleted_SMS_Doctor(v.Patient));

    public Task HandleAppointmentApprovedAsync(AppointmentApproved evt, OutboxMessage message, CancellationToken ct)
        => NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentApproved_Patient(v.Patient, v.Doctor, v.Start, v.End),
            v => AppointmentApproved_SMS_Patient(v.Patient, v.Doctor, v.Start),
            v => AppointmentApproved_Doctor(v.Doctor, v.Patient, v.Start, v.End));

    public Task HandleAppointmentRejectedAsync(AppointmentRejected evt, OutboxMessage message, CancellationToken ct)
        => NotifyAsync(evt.AppointmentId, message, ct,
            v => AppointmentRejected_Patient(v.Patient, v.Doctor, v.Start, evt.Reason),
            v => AppointmentRejected_SMS_Patient(v.Patient, v.Doctor, v.Start));

    public async Task HandleFollowUpCreatedAsync(FollowUpCreated evt, OutboxMessage message, CancellationToken ct)
        {
        var followUp = await _followUps.GetByIdAsync(evt.FollowUpId, ct);
        if (followUp is null || followUp.InitialNotificationSent) return;

        await NotifyAsync(followUp.AppointmentId, message, ct,
            v => FollowUpCreated_Patient(v.Patient, v.Doctor, followUp.DueBy.ToLocalTime(), followUp.Reason));

        followUp.MarkInitialNotificationSent();
        }

    public async Task HandleFollowUpReminderDueAsync(FollowUpReminderDue evt, OutboxMessage message, CancellationToken ct)
        {
        var followUp = await _followUps.GetByIdAsync(evt.FollowUpId, ct);

        // Completed or cancelled between queueing and sending: nothing to remind about.
        if (followUp is null || followUp.Status != FollowUpStatus.Pending) return;

        var dueBy = followUp.DueBy.ToLocalTime();

        await NotifyAsync(followUp.AppointmentId, message, ct,
            v => FollowUpReminder_Patient(v.Patient, v.Doctor, dueBy, followUp.Reason),
            v => FollowUpReminder_SMS(v.Patient, v.Doctor, dueBy));
        }

    private sealed record Visit(
        string Patient, string Doctor, DateTimeOffset Start, DateTimeOffset End, AppointmentType Type);

    private async Task NotifyAsync(
        long appointmentId, OutboxMessage message, CancellationToken ct,
        Func<Visit, (string Subject, string HtmlBody)> patientEmail,
        Func<Visit, string>? patientSms = null,
        Func<Visit, (string Subject, string HtmlBody)>? doctorEmail = null,
        Func<Visit, string>? doctorSms = null)
        {
        var appointment = await _appointments.GetForDisplayAsync(appointmentId, ct);
        if (appointment is null) return;

        var visit = new Visit(
            appointment.Patient?.User?.FullName ?? "Patient",
            appointment.Provider?.Name ?? "Doctor",
            appointment.When.Start.ToLocalTime(),
            appointment.When.End.ToLocalTime(),
            appointment.Type);

        var failures = new List<Exception>();

        await SendAsync("patient", appointment.Patient?.User?.Email, appointment.Patient?.User?.Phone,
            patientEmail(visit), patientSms?.Invoke(visit));

        if (doctorEmail is not null || doctorSms is not null)
            {
            var doctor = await _contacts.GetDoctorByProviderIdAsync(appointment.ProviderId, ct);
            await SendAsync("doctor", doctor?.User?.Email, doctor?.User?.Phone,
                doctorEmail?.Invoke(visit), doctorSms?.Invoke(visit));
            }

        // Every recipient got a chance before the failure is reported, so one bad
        // address does not hold up the others.
        if (failures.Count > 0) throw new AggregateException(failures);

        async Task SendAsync(string who, string? email, string? phone, (string Subject, string HtmlBody)? mail, string? sms)
            {
            if (mail is { } m && !string.IsNullOrWhiteSpace(email))
                await OnceAsync($"{who}-email", () =>
                    _sender.SendEmailAsync(email, m.Subject, WithAppUrl(m.HtmlBody), ct));

            if (sms is not null && !string.IsNullOrWhiteSpace(phone))
                await OnceAsync($"{who}-sms", () => _sender.SendSmsAsync(phone, WithAppUrl(sms), ct));
            }

        async Task OnceAsync(string key, Func<Task> send)
            {
            if (message.WasDelivered(key)) return;

            try
                {
                await send();
                message.MarkDelivered(key);
                }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                failures.Add(ex);
                }
            }
        }

    private string WithAppUrl(string text)
        => text.Replace(AppUrlPlaceholder, _options.CurrentValue.AppBaseUrl.TrimEnd('/'));
    }
