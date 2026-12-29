using Clinix.Application.Security;

namespace Clinix.Web.Services;

public class CurrentUserService : ICurrentUserService
    {
    private readonly IActorProvider _actors;

    public CurrentUserService(IActorProvider actors) => _actors = actors;

    public async Task<CurrentUserInfo> GetCurrentUserAsync()
        => await _actors.GetAsync() is { } actor
            ? new CurrentUserInfo(
                true, actor.UserId, actor.Name, actor.Roles.FirstOrDefault() ?? "",
                actor.ProviderId, actor.PatientId, actor.Roles.LastOrDefault())
            : CurrentUserInfo.Anonymous;
    }
