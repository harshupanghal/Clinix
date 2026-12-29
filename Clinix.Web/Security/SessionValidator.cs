using System.Security.Claims;
using Clinix.Application.DTOs;
using Clinix.Application.Security;
using Clinix.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Clinix.Web.Security;

/// <summary>Names shared by the cookie, the login page and the logout page.</summary>
public static class AuthConstants
    {
    public const string Scheme = "clx-auth";
    public const string Cookie = "clx-cookie";
    public const string StampClaim = "clx-stamp";

    public static ClaimsPrincipal CreatePrincipal(LoginResult login)
        {
        var claims = new List<Claim>
            {
            new(ClaimTypes.NameIdentifier, login.UserId!.Value.ToString()),
            new(ClaimTypes.Name, login.Fullname ?? string.Empty),
            new(ClaimTypes.Role, login.Role ?? string.Empty),
            new(StampClaim, login.SecurityStamp ?? string.Empty)
            };

        // Staff carry their position as a second role, but only one we know.
        if (login.Position is { } position && Roles.StaffPositions.Contains(position))
            claims.Add(new Claim(ClaimTypes.Role, position));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
        }
    }

/// <summary>
/// Checks that a signed-in session is still allowed.
///
/// A cookie on its own stays valid until it expires, so without this a
/// deactivated account, or someone holding a stolen cookie after the password was
/// changed, would keep access for days.
/// </summary>
public sealed class SessionValidator
    {
    // One page load makes many requests. The cache turns those into one query,
    // at the cost of a revoked session surviving for at most this long.
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly IMemoryCache _cache;

    public SessionValidator(IServiceScopeFactory scopes, IMemoryCache cache)
        {
        _scopes = scopes;
        _cache = cache;
        }

    public async Task<bool> IsValidAsync(ClaimsPrincipal? user, CancellationToken ct = default)
        {
        var stamp = user?.FindFirstValue(AuthConstants.StampClaim);

        if (string.IsNullOrEmpty(stamp)
            || !long.TryParse(user!.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return false;

        var current = await _cache.GetOrCreateAsync($"stamp:{userId}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;

            await using var scope = _scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ClinixDbContext>().Users
                .Where(u => u.Id == userId && !u.IsDeleted)
                .Select(u => u.SecurityStamp)
                .FirstOrDefaultAsync(ct);
        });

        // A sign-in straight after a password change carries a newer stamp than
        // the cached one, so a mismatch is confirmed before anyone is rejected.
        if (current == stamp) return true;

        _cache.Remove($"stamp:{userId}");
        await using var fresh = _scopes.CreateAsyncScope();
        return await fresh.ServiceProvider.GetRequiredService<ClinixDbContext>().Users
            .AnyAsync(u => u.Id == userId && !u.IsDeleted && u.SecurityStamp == stamp, ct);
        }

    /// <summary>Cookie event: signs the browser out when the session is no longer valid.</summary>
    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
        {
        var validator = context.HttpContext.RequestServices.GetRequiredService<SessionValidator>();
        if (await validator.IsValidAsync(context.Principal, context.HttpContext.RequestAborted)) return;

        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(AuthConstants.Scheme);
        }
    }

/// <summary>
/// The same check for an open Blazor circuit, which makes no further HTTP
/// requests and would otherwise never notice.
/// </summary>
public sealed class CircuitSessionRevalidator : RevalidatingServerAuthenticationStateProvider
    {
    private readonly SessionValidator _validator;

    public CircuitSessionRevalidator(ILoggerFactory loggerFactory, SessionValidator validator) : base(loggerFactory)
        => _validator = validator;

    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(1);

    protected override Task<bool> ValidateAuthenticationStateAsync(AuthenticationState state, CancellationToken ct)
        => _validator.IsValidAsync(state.User, ct);
    }
