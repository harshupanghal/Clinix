using System.Security.Claims;
using Clinix.Application.Security;
using Clinix.Infrastructure.Persistence;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Clinix.Web.Security;

/// <summary>
/// Tells the application layer who is signed in, from the same source the
/// components use, so a revoked session loses access to the services as well.
/// </summary>
public sealed class ActorProvider : IActorProvider
    {
    private readonly AuthenticationStateProvider _authentication;
    private readonly IServiceScopeFactory _scopes;

    // A user's patient or provider record never changes, and this service lives
    // as long as the circuit, so one lookup is enough.
    private (long UserId, long? PatientId, long? ProviderId)? _links;

    public ActorProvider(AuthenticationStateProvider authentication, IServiceScopeFactory scopes)
        {
        _authentication = authentication;
        _scopes = scopes;
        }

    public async Task<Actor?> GetAsync(CancellationToken ct = default)
        {
        var user = (await _authentication.GetAuthenticationStateAsync()).User;

        if (user.Identity?.IsAuthenticated != true
            || !long.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return null;

        if (_links?.UserId != userId) _links = await LoadLinksAsync(userId, ct);

        return new Actor(
            userId,
            user.Identity.Name ?? "User",
            user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList(),
            _links?.PatientId,
            _links?.ProviderId);
        }

    // Its own scope: this can be called in the middle of a transaction on the
    // caller's DbContext, which cannot run a second query at the same time.
    private async Task<(long, long?, long?)> LoadLinksAsync(long userId, CancellationToken ct)
        {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ClinixDbContext>();

        var patientId = await db.Patients
            .Where(p => p.UserId == userId).Select(p => (long?)p.PatientId).FirstOrDefaultAsync(ct);
        var providerId = await db.Doctors
            .Where(d => d.UserId == userId && d.IsActive).Select(d => (long?)d.ProviderId).FirstOrDefaultAsync(ct);

        return (userId, patientId, providerId);
        }
    }
