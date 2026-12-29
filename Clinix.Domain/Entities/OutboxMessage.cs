namespace Clinix.Domain.Entities;

/// <summary>
/// A domain event captured in the same transaction as the business change that
/// raised it, for a relay to deliver afterwards (the transactional outbox
/// pattern).
///
/// Delivery is at-least-once: a message can be handled more than once if a
/// worker dies mid-flight, so handlers must be idempotent.
/// </summary>
public class OutboxMessage
    {
    public long Id { get; set; }

    public string Type { get; set; } = null!;

    public string PayloadJson { get; set; } = null!;

    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;

    public bool Processed { get; set; }

    public DateTime? ProcessedAtUtc { get; set; }

    public int AttemptCount { get; set; }

    public string? Channel { get; set; }

    /// <summary>
    /// Earliest time this message may next be attempted. Pushed forward on each
    /// failure to give exponential backoff with jitter.
    /// </summary>
    public DateTime NextAttemptAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Lease expiry for the worker currently holding this message. A row whose
    /// lease has expired is available again, so a worker that crashes mid-send
    /// does not strand its messages.
    /// </summary>
    public DateTime? LockedUntilUtc { get; set; }

    /// <summary>Identifies the worker holding the lease; for diagnostics.</summary>
    public string? LockedBy { get; set; }

    /// <summary>
    /// Set when the message has exhausted its retries. Dead-lettered messages
    /// are parked for inspection and replay, never silently discarded.
    /// </summary>
    public DateTime? DeadLetteredAtUtc { get; set; }

    /// <summary>
    /// Comma-separated deliveries that already succeeded, such as "patient-email".
    /// One event notifies several people over several channels, so a retry has to
    /// skip the ones that got through: a broken SMS setup must not re-send the
    /// same email on every attempt.
    /// </summary>
    public string? Delivered { get; set; }

    public bool WasDelivered(string key)
        => Delivered?.Split(',').Contains(key) == true;

    public void MarkDelivered(string key)
        => Delivered = string.IsNullOrEmpty(Delivered) ? key : $"{Delivered},{key}";

    /// <summary>Last failure detail, kept so a dead letter can be diagnosed.</summary>
    public string? LastError { get; set; }
    }
