using System.Text.Json;
using Clinix.Domain.Entities;
using Clinix.Domain.Events;
using Clinix.Infrastructure.Notifications;
using Clinix.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Clinix.Infrastructure.Background;

/// <summary>
/// Relays outbox messages to their notification handlers.
///
/// Safe to run on several instances at once. Each tick claims a batch by
/// stamping a time-boxed lease on the rows in a single atomic UPDATE, so two
/// workers never take the same message. If a worker dies mid-send the lease
/// expires and the message returns to the pool, which makes delivery
/// at-least-once - so handlers must be idempotent.
///
/// Failures back off exponentially with jitter. A message that exhausts its
/// attempts is dead-lettered along with its error rather than silently dropped.
/// </summary>
public sealed class OutboxProcessorWorker : BackgroundService
    {
    private const int BatchSize = 20;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OutboxProcessorWorker> _logger;
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}";

    public OutboxProcessorWorker(IServiceScopeFactory scopeFactory, ILogger<OutboxProcessorWorker> logger)
        {
        _scopeFactory = scopeFactory;
        _logger = logger;
        }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
        _logger.LogInformation(
            "Outbox relay started. WorkerId={WorkerId} PollInterval={PollSeconds}s MaxAttempts={MaxAttempts}",
            _workerId, PollInterval.TotalSeconds, MaxAttempts);

        using var timer = new PeriodicTimer(PollInterval);

        try
            {
            do
                {
                try
                    {
                    await ProcessBatchAsync(stoppingToken);
                    }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                    throw;
                    }
                catch (Exception ex)
                    {
                    // One bad tick must not take the relay down.
                    _logger.LogError(ex, "Outbox relay tick failed; retrying next interval");
                    }
                }
            while (await timer.WaitForNextTickAsync(stoppingToken));
            }
        catch (OperationCanceledException)
            {
            _logger.LogInformation("Outbox relay stopping. WorkerId={WorkerId}", _workerId);
            }
        }

    /// <summary>Claims and delivers one batch.</summary>
    public async Task ProcessBatchAsync(CancellationToken ct)
        {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();
        var handlers = scope.ServiceProvider.GetRequiredService<NotificationHandlers>();

        var claimed = await ClaimBatchAsync(db, ct);
        if (claimed.Count == 0) return;

        _logger.LogInformation("Outbox relay claimed {Count} message(s)", claimed.Count);

        foreach (var message in claimed)
            {
            if (ct.IsCancellationRequested) break;

            // A slow mail server can outlast the lease. Leave the rest for whoever claims them next.
            if (message.LockedUntilUtc <= DateTime.UtcNow) break;

            // Committed per message: a failure late in the batch must not cause
            // already-delivered messages to be sent again on the next tick.
            try
                {
                await DispatchAsync(message, handlers, ct);

                message.Processed = true;
                message.ProcessedAtUtc = DateTime.UtcNow;
                message.LockedUntilUtc = null;
                message.LockedBy = null;
                await db.SaveChangesAsync(ct);

                _logger.LogInformation(
                    "Outbox message {MessageId} ({Type}) delivered", message.Id, message.Type);
                }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                // Shutting down is not a delivery failure. The lease expires and
                // the message is picked up again after the restart.
                throw;
                }
            catch (Exception ex)
                {
                await RecordFailureAsync(db, message, ex, ct);
                }
            }
        }

    /// <summary>
    /// Atomically leases up to <see cref="BatchSize"/> due messages to this
    /// worker and returns them. UPDATE ... OUTPUT is a single statement, so
    /// concurrent workers cannot claim overlapping sets; READPAST skips rows
    /// another worker is mid-claim on instead of blocking behind them.
    /// </summary>
    private async Task<List<OutboxMessage>> ClaimBatchAsync(ClinixDbContext db, CancellationToken ct)
        {
        var now = DateTime.UtcNow;
        var leaseUntil = now.Add(LeaseDuration);

        // The isolation level is stated because SQL Server keeps it on a pooled
        // connection: after a booking, which is serializable, this query could
        // inherit that level, and READPAST is not allowed there.
        var sql = $@"
            SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
            UPDATE TOP ({BatchSize}) m
            SET m.[LockedUntilUtc] = {{0}},
                m.[LockedBy]       = {{1}}
            OUTPUT INSERTED.*
            FROM [OutboxMessages] AS m WITH (ROWLOCK, READPAST, UPDLOCK)
            WHERE m.[Processed] = 0
              AND m.[DeadLetteredAtUtc] IS NULL
              AND m.[AttemptCount] < {MaxAttempts}
              AND m.[NextAttemptAtUtc] <= {{2}}
              AND (m.[LockedUntilUtc] IS NULL OR m.[LockedUntilUtc] < {{3}})";

        return await db.OutboxMessages
            .FromSqlRaw(sql, leaseUntil, _workerId, now, now)
            .ToListAsync(ct);
        }

    private async Task RecordFailureAsync(
        ClinixDbContext db, OutboxMessage message, Exception ex, CancellationToken ct)
        {
        message.AttemptCount++;
        message.LastError = Truncate(ex.Message, 2000);
        message.LockedUntilUtc = null;
        message.LockedBy = null;

        // Retrying cannot fix a message this build does not know how to route or read.
        var isPermanent = ex is NotSupportedException or JsonException;

        if (isPermanent || message.AttemptCount >= MaxAttempts)
            {
            message.DeadLetteredAtUtc = DateTime.UtcNow;

            _logger.LogError(ex,
                "Outbox message {MessageId} ({Type}) dead-lettered after {Attempts} attempts",
                message.Id, message.Type, message.AttemptCount);
            }
        else
            {
            message.NextAttemptAtUtc = DateTime.UtcNow.Add(BackoffFor(message.AttemptCount));

            _logger.LogWarning(ex,
                "Outbox message {MessageId} ({Type}) failed on attempt {Attempt}; next attempt {NextAttempt:o}",
                message.Id, message.Type, message.AttemptCount, message.NextAttemptAtUtc);
            }

        try
            {
            await db.SaveChangesAsync(ct);
            }
        catch (Exception saveEx)
            {
            // The lease expires on its own, so the message is not stranded.
            _logger.LogError(saveEx,
                "Could not persist failure state for outbox message {MessageId}", message.Id);
            }
        }

    /// <summary>Exponential backoff with jitter, so retries after an outage do not thunder.</summary>
    private static TimeSpan BackoffFor(int attempt)
        {
        var seconds = Math.Min(Math.Pow(2, attempt) * 15, TimeSpan.FromHours(1).TotalSeconds);
        var jitter = Random.Shared.NextDouble() * 0.3 * seconds;

        return TimeSpan.FromSeconds(seconds + jitter);
        }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    private static async Task DispatchAsync(OutboxMessage msg, NotificationHandlers handlers, CancellationToken ct)
        {
        switch (msg.Type)
            {
            case nameof(AppointmentScheduled):
                await HandleAsync<AppointmentScheduled>(msg, handlers.HandleAppointmentScheduledAsync, ct);
                break;

            case nameof(AppointmentCancelled):
                await HandleAsync<AppointmentCancelled>(msg, handlers.HandleAppointmentCancelledAsync, ct);
                break;

            case nameof(AppointmentRescheduled):
                await HandleAsync<AppointmentRescheduled>(msg, handlers.HandleAppointmentRescheduledAsync, ct);
                break;

            case nameof(AppointmentCompleted):
                await HandleAsync<AppointmentCompleted>(msg, handlers.HandleAppointmentCompletedAsync, ct);
                break;

            case nameof(AppointmentApproved):
                await HandleAsync<AppointmentApproved>(msg, handlers.HandleAppointmentApprovedAsync, ct);
                break;

            case nameof(AppointmentRejected):
                await HandleAsync<AppointmentRejected>(msg, handlers.HandleAppointmentRejectedAsync, ct);
                break;

            case nameof(FollowUpCreated):
                await HandleAsync<FollowUpCreated>(msg, handlers.HandleFollowUpCreatedAsync, ct);
                break;

            case nameof(FollowUpReminderDue):
                await HandleAsync<FollowUpReminderDue>(msg, handlers.HandleFollowUpReminderDueAsync, ct);
                break;

            case nameof(FollowUpCompleted):
                // Recorded for the event history; nobody is notified about it.
                break;

            default:
                // Unroutable: dead-letter rather than burn retries on it.
                throw new NotSupportedException(
                    $"No handler registered for outbox message type '{msg.Type}'.");
            }
        }

    private static async Task HandleAsync<TEvent>(
        OutboxMessage msg, Func<TEvent, OutboxMessage, CancellationToken, Task> handler, CancellationToken ct)
        {
        var payload = JsonSerializer.Deserialize<TEvent>(msg.PayloadJson)
            ?? throw new InvalidOperationException(
                $"Outbox message {msg.Id} payload does not deserialize to {typeof(TEvent).Name}.");

        await handler(payload, msg, ct);
        }
    }
