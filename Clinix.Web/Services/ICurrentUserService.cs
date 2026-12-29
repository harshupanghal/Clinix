namespace Clinix.Web.Services;

public interface ICurrentUserService
    {
    Task<CurrentUserInfo> GetCurrentUserAsync();
    }

/// <summary>The signed-in user as the pages need it. Role is the primary one; staff also have a position.</summary>
public record CurrentUserInfo(
    bool IsAuthenticated,
    long UserId,
    string UserName,
    string Role,
    long? ProviderId = null,
    long? PatientId = null)
    {
    public static readonly CurrentUserInfo Anonymous = new(false, 0, "", "");
    }
