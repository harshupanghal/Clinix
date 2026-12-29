using Clinix.Application.Common;
using Clinix.Application.DTOs;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Security;
using Clinix.Domain.Entities.ApplicationUsers;
using Clinix.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Clinix.Infrastructure.Services;

public class AuthenticationService : IAuthenticationService
    {
    public const int MaxFailedAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private const string InvalidCredentials = "The phone number or password is not correct.";

    private static readonly PasswordHasher<User> Hasher = new();

    // Verified when the account does not exist, so that response takes as long
    // as a wrong password and does not reveal which phone numbers are registered.
    private static readonly string DummyHash = Hasher.HashPassword(new User(), Guid.NewGuid().ToString());

    private readonly ClinixDbContext _db;
    private readonly TimeProvider _clock;
    private readonly ILogger<AuthenticationService> _logger;

    public AuthenticationService(ClinixDbContext db, TimeProvider clock, ILogger<AuthenticationService> logger)
        {
        _db = db;
        _clock = clock;
        _logger = logger;
        }

    public async Task<LoginResult> ValidateCredentialsAsync(string phone, string password, CancellationToken ct = default)
        {
        if (string.IsNullOrWhiteSpace(phone) || string.IsNullOrWhiteSpace(password))
            return LoginResult.Failed("Phone number and password are required.");
        if (password.Length > PasswordPolicy.MaximumLength)
            return LoginResult.Failed(InvalidCredentials);

        var normalized = PhoneNumbers.Normalize(phone);
        var user = await _db.Users.AsNoTracking()
            .FirstOrDefaultAsync(u => !u.IsDeleted && u.Phone == normalized, ct);

        if (user is null)
            {
            Hasher.VerifyHashedPassword(new User(), DummyHash, password);
            return LoginResult.Failed(InvalidCredentials);
            }

        var now = _clock.GetUtcNow().UtcDateTime;

        if (user.LockoutEndUtc > now)
            return LoginResult.Failed("Too many failed attempts. Please try again in 15 minutes.");

        var verification = Hasher.VerifyHashedPassword(user, user.PasswordHash, password);

        if (verification == PasswordVerificationResult.Failed)
            {
            await RecordFailureAsync(user.Id, now, ct);
            return LoginResult.Failed(InvalidCredentials);
            }

        var rehash = verification == PasswordVerificationResult.SuccessRehashNeeded
            ? Hasher.HashPassword(user, password)
            : user.PasswordHash;

        if (user.FailedLoginCount > 0 || user.LockoutEndUtc is not null || rehash != user.PasswordHash)
            {
            await _db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(set => set
                .SetProperty(u => u.FailedLoginCount, 0)
                .SetProperty(u => u.LockoutEndUtc, (DateTime?)null)
                .SetProperty(u => u.PasswordHash, rehash), ct);
            }

        var position = user.Role == Roles.Staff
            ? await _db.Staffs.Where(s => s.UserId == user.Id && s.IsActive).Select(s => s.Position).FirstOrDefaultAsync(ct)
            : null;

        return new LoginResult(
            true, null, user.Id, user.FullName, user.Email, user.Phone, user.Role, position, user.SecurityStamp);
        }

    /// <summary>
    /// Counts the failure in one atomic UPDATE, so parallel guesses cannot all
    /// read the same count and slip past the limit.
    /// </summary>
    private async Task RecordFailureAsync(long userId, DateTime now, CancellationToken ct)
        {
        var lockUntil = now.Add(LockoutDuration);

        await _db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set
            .SetProperty(u => u.LockoutEndUtc,
                u => u.FailedLoginCount + 1 >= MaxFailedAttempts ? lockUntil : u.LockoutEndUtc)
            .SetProperty(u => u.FailedLoginCount,
                u => u.FailedLoginCount + 1 >= MaxFailedAttempts ? 0 : u.FailedLoginCount + 1), ct);

        _logger.LogWarning("Failed sign-in for account {UserId}", userId);
        }
    }
