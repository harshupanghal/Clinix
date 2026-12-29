namespace Clinix.Application.DTOs;

public record LoginResult(
    bool IsSuccess,
    string? Error,
    long? UserId,
    string? Fullname,
    string? Email,
    string? Phone,
    string? Role,
    string? Position = null,
    string? SecurityStamp = null
    )
    {
    public static LoginResult Failed(string error) => new(false, error, null, null, null, null, null);
    }

