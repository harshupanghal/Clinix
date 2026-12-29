using Clinix.Application.Interfaces;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Options;
using Clinix.Domain.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Clinix.Infrastructure.Background;

/// <summary>
/// Finds follow-ups that are coming due and queues one reminder for each.
///
/// It sends nothing itself. Marking the follow-up as reminded and writing the
/// outbox message happen in one transaction, so delivery inherits the outbox's
/// retries, and the row version means that when several instances scan at once
/// only one of them queues the reminder.
/// </summary>
public sealed class FollowUpReminderWorker : BackgroundService
    {
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<ReminderOptions> _reminders;
    private readonly IOptionsMonitor<NotificationsOptions> _notifications;
    private readonly TimeProvider _clock;
    private readonly ILogger<FollowUpReminderWorker> _logger;

    public FollowUpReminderWorker(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<ReminderOptions> reminders,
        IOptionsMonitor<NotificationsOptions> notifications,
        TimeProvider clock,
        ILogger<FollowUpReminderWorker> logger)
        {
        _scopeFactory = scopeFactory;
        _reminders = reminders;
        _notifications = notifications;
        _clock = clock;
        _logger = logger;
        }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
        var interval = TimeSpan.FromSeconds(Math.Max(5, _reminders.CurrentValue.IntervalSeconds));
        _logger.LogInformation("Follow-up reminder scan started, every {Interval}", interval);

        using var timer = new PeriodicTimer(interval);

        try
            {
            while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                // With notifications off, leave follow-ups unmarked so they are
                // still reminded once somebody turns notifications on.
                if (!_notifications.CurrentValue.Enabled) continue;

                try
                    {
                    await ScanAsync(stoppingToken);
                    }
                catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                    // One bad scan, such as a brief database outage, must not
                    // stop reminders until the next restart.
                    _logger.LogError(ex, "Follow-up reminder scan failed; retrying next interval");
                    }
                }
            }
        catch (OperationCanceledException)
            {
            _logger.LogInformation("Follow-up reminder scan stopping");
            }
        }

    /// <summary>Queues a reminder for every follow-up due within the look-ahead window. Returns how many.</summary>
    public async Task<int> ScanAsync(CancellationToken ct)
        {
        var now = _clock.GetUtcNow();
        List<long> due;

        using (var scope = _scopeFactory.CreateScope())
            {
            var followUps = scope.ServiceProvider.GetRequiredService<IFollowUpRepository>();
            due = (await followUps.GetPendingDueAsync(now.AddMinutes(_reminders.CurrentValue.LookAheadMinutes), ct))
                .Select(f => f.Id)
                .ToList();
            }

        var queued = 0;

        foreach (var id in due)
            {
            using var scope = _scopeFactory.CreateScope();
            var followUps = scope.ServiceProvider.GetRequiredService<IFollowUpRepository>();
            var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            try
                {
                var requested = await uow.ExecuteInTransactionAsync(async token =>
                {
                    var followUp = await followUps.GetByIdAsync(id, token);
                    return followUp?.RequestReminder(now) == true;
                }, ct: ct);

                if (requested) queued++;
                }
            catch (DbUpdateConcurrencyException)
                {
                _logger.LogDebug("Follow-up {FollowUpId} was handled by another instance", id);
                }
            }

        if (queued > 0) _logger.LogInformation("Queued {Count} follow-up reminder(s)", queued);
        return queued;
        }
    }
