namespace Clinix.Domain.Entities;

/// <summary>One line in the log of who viewed or changed what. The database refuses to change or delete them.</summary>
public sealed class AuditEntry
    {
    public const string Viewed = "Viewed";
    public const string Created = "Created";
    public const string Changed = "Changed";
    public const string Deleted = "Deleted";

    public long Id { get; private set; }
    public DateTime AtUtc { get; init; }

    /// <summary>Null when nobody was signed in, such as during sign-up or for a background task.</summary>
    public long? ActorUserId { get; init; }
    public required string ActorName { get; init; }
    public required string ActorRole { get; init; }

    public required string Action { get; init; }
    public required string Subject { get; init; }
    public long SubjectId { get; init; }
    public long? PatientId { get; init; }

    /// <summary>Which fields changed. Names only, so the log does not become a second copy of the records.</summary>
    public string? Details { get; init; }
    }
