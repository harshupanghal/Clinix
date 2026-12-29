namespace Clinix.Application.Security;

/// <summary>Role names as they appear in the auth cookie.</summary>
public static class Roles
    {
    public const string Admin = "Admin";
    public const string Doctor = "Doctor";
    public const string Patient = "Patient";

    /// <summary>Every non-clinical employee. They also carry their position as a second role.</summary>
    public const string Staff = "Staff";

    public const string Chemist = "Chemist";
    public const string Receptionist = "Receptionist";

    /// <summary>Positions a staff account may hold. Anything else would grant an unknown role.</summary>
    public static readonly IReadOnlyList<string> StaffPositions = [Chemist, Receptionist];
    }

/// <summary>Who is performing the current operation.</summary>
public sealed record Actor(
    long UserId,
    string Name,
    IReadOnlyCollection<string> Roles,
    long? PatientId = null,
    long? ProviderId = null)
    {
    public bool IsInRole(string role) => Roles.Contains(role);

    public bool IsAdmin => IsInRole(Security.Roles.Admin);
    }

/// <summary>Resolves the signed-in user. Returns null when nobody is signed in.</summary>
public interface IActorProvider
    {
    Task<Actor?> GetAsync(CancellationToken ct = default);
    }

/// <summary>The caller is not allowed to do this. The message is safe to show.</summary>
public sealed class ForbiddenException : Exception
    {
    public ForbiddenException(string message = "You do not have permission to do that.") : base(message) { }
    }
