using System.Net;
using System.Net.Mail;
using System.Text;
using Clinix.Application.Common;
using Clinix.Application.Interfaces;
using Clinix.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace Clinix.Infrastructure.Messaging;

/// <summary>
/// Delivers notifications over SMTP and Twilio.
///
/// Recipients and message bodies are PII, so nothing here logs them in the
/// clear - addresses are masked and content is reduced to a length. Failures
/// are rethrown so the outbox relay can count the attempt, back off, and
/// eventually dead-letter the message rather than losing it.
/// </summary>
public sealed class RealNotificationSender : INotificationSender
    {
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(30);

    private readonly IOptionsMonitor<NotificationsOptions> _options;
    private readonly ILogger<RealNotificationSender> _logger;

    // IOptionsMonitor rather than IOptions: this is a singleton, and reading a
    // snapshot once at construction would pin stale configuration for the life
    // of the process.
    public RealNotificationSender(
        IOptionsMonitor<NotificationsOptions> options,
        ILogger<RealNotificationSender> logger)
        {
        _options = options;
        _logger = logger;
        }

    public async Task SendEmailAsync(string to, string subject, string body, CancellationToken ct = default)
        {
        var opts = _options.CurrentValue;

        if (!opts.Enabled)
            {
            _logger.LogInformation(
                "Email suppressed (notifications disabled). To={To} Subject={Subject}",
                Pii.Email(to), subject);
            return;
            }

        if (string.IsNullOrWhiteSpace(opts.Smtp.Host))
            {
            _logger.LogWarning("SMTP is not configured; email to {To} was not sent.", Pii.Email(to));
            return;
            }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);

        try
            {
            using var client = new SmtpClient(opts.Smtp.Host, opts.Smtp.Port)
                {
                EnableSsl = opts.Smtp.EnableSsl,
                // Some internal relays accept mail without signing in.
                Credentials = string.IsNullOrWhiteSpace(opts.Smtp.User)
                    ? null
                    : new NetworkCredential(opts.Smtp.User, opts.Smtp.Password)
                };

            using var message = new MailMessage(
                new MailAddress(opts.Smtp.FromEmail, opts.Smtp.FromName),
                new MailAddress(to))
                {
                // A line break in a name would otherwise be a header injection attempt.
                Subject = subject.ReplaceLineEndings(" "),
                Body = body,
                IsBodyHtml = true,
                BodyEncoding = Encoding.UTF8,
                SubjectEncoding = Encoding.UTF8
                };

            await client.SendMailAsync(message, timeout.Token);

            _logger.LogInformation(
                "Email sent. To={To} Subject={Subject} Body={Body}",
                Pii.Email(to), subject, Pii.Content(body));
            }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            _logger.LogError("Email to {To} timed out after {Seconds}s.", Pii.Email(to), SendTimeout.TotalSeconds);
            throw new TimeoutException($"SMTP send exceeded {SendTimeout.TotalSeconds}s.");
            }
        catch (Exception ex)
            {
            _logger.LogError(ex, "Email to {To} failed.", Pii.Email(to));
            throw;
            }
        }

    public async Task SendSmsAsync(string to, string message, CancellationToken ct = default)
        {
        var opts = _options.CurrentValue;

        var twilioConfigured =
            !string.IsNullOrWhiteSpace(opts.Twilio.AccountSid)
            && !string.IsNullOrWhiteSpace(opts.Twilio.AuthToken)
            && !string.IsNullOrWhiteSpace(opts.Twilio.FromPhone);

        if (!opts.Enabled)
            {
            _logger.LogInformation(
                "SMS suppressed (notifications disabled). To={To} Body={Body}",
                Pii.Phone(to), Pii.Content(message));
            return;
            }

        if (!twilioConfigured)
            {
            _logger.LogWarning("Twilio is not configured; SMS to {To} was not sent.", Pii.Phone(to));
            return;
            }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(SendTimeout);

        try
            {
            var client = new TwilioRestClient(opts.Twilio.AccountSid, opts.Twilio.AuthToken);

            // The Twilio SDK takes no cancellation token, so the timeout is applied from outside.
            var sent = await MessageResource.CreateAsync(
                to: new PhoneNumber(ToInternational(to, opts.DefaultCountryCode)),
                from: new PhoneNumber(opts.Twilio.FromPhone),
                body: message,
                client: client).WaitAsync(timeout.Token);

            _logger.LogInformation(
                "SMS sent. To={To} Sid={Sid} Status={Status} Body={Body}",
                Pii.Phone(to), sent.Sid, sent.Status, Pii.Content(message));
            }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            _logger.LogError("SMS to {To} timed out after {Seconds}s.", Pii.Phone(to), SendTimeout.TotalSeconds);
            throw new TimeoutException($"Twilio send exceeded {SendTimeout.TotalSeconds}s.");
            }
        catch (Exception ex)
            {
            _logger.LogError(ex, "SMS to {To} failed.", Pii.Phone(to));
            throw;
            }
        }

    /// <summary>Numbers are stored as typed, usually without a country code. SMS gateways reject those.</summary>
    public static string ToInternational(string phone, string defaultCountryCode)
        {
        var normalized = PhoneNumbers.Normalize(phone);
        if (normalized.StartsWith('+')) return normalized;

        // A leading 0 is the domestic trunk prefix and is dropped internationally.
        return "+" + defaultCountryCode.TrimStart('+') + normalized.TrimStart('0');
        }
    }
