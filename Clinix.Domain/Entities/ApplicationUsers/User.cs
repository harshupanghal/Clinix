using System;

namespace Clinix.Domain.Entities.ApplicationUsers;

public class User
    {
    public long Id { get; set; }
    public string FullName { get; set; } = null!;
    public string Email { get; set; } = null!;
    public string Phone { get; set; } = null!;
    public string PasswordHash { get; set; } = null!;
    public string Role { get; set; } = null!; // "Admin","Patient","Doctor","Chemist","Receptionist

    /// <summary>
    /// Changes whenever existing sessions must end (password change, role change,
    /// deactivation). The auth cookie carries a copy and is rejected on mismatch.
    /// </summary>
    public string SecurityStamp { get; set; } = NewSecurityStamp();

    public int FailedLoginCount { get; set; }

    public DateTime? LockoutEndUtc { get; set; }

    public static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    public bool IsDeleted { get; set; } = false;
    public bool IsProfileCompleted { get; set; } = false;
    public string? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

