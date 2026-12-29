using Clinix.Application.Common;
using Clinix.Application.Interfaces.Functionalities;
using Clinix.Application.Interfaces.UserRepo;
using Clinix.Application.Security;
using Clinix.Domain.Common;
using Clinix.Domain.Entities.ApplicationUsers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;

namespace Clinix.Application.Services;

public interface IAccountService
    {
    /// <summary>Changes the signed-in user's own password. Ends all of their sessions, this one included.</summary>
    Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default);

    /// <summary>Administrator sets a new password for someone who is locked out.</summary>
    Task<Result> ResetPasswordAsync(long userId, string newPassword, CancellationToken ct = default);
    }

public sealed class AccountService : IAccountService
    {
    private readonly IUserRepository _users;
    private readonly AccessGuard _guard;
    private readonly IUnitOfWork _uow;
    private readonly PasswordHasher<User> _hasher = new();
    private readonly ILogger<AccountService> _logger;

    public AccountService(IUserRepository users, AccessGuard guard, IUnitOfWork uow, ILogger<AccountService> logger)
        {
        _users = users;
        _guard = guard;
        _uow = uow;
        _logger = logger;
        }

    public async Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, CancellationToken ct = default)
        {
        var actor = await _guard.RequireSignedInAsync(ct);

        if (PasswordPolicy.Validate(newPassword) is { } weakness) return Result.Failure(weakness);
        if (newPassword == currentPassword) return Result.Failure("The new password must be different.");

        var user = await _users.GetByIdAsync(actor.UserId, ct);
        if (user is null) return Result.Failure("User not found.");

        if (_hasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword ?? string.Empty)
            == PasswordVerificationResult.Failed)
            return Result.Failure("Your current password is not correct.");

        await SetAsync(user, newPassword, actor.Name, ct);
        return Result.Success("Password changed. Please sign in again.");
        }

    public async Task<Result> ResetPasswordAsync(long userId, string newPassword, CancellationToken ct = default)
        {
        var admin = await _guard.RequireAdminAsync(ct);

        if (PasswordPolicy.Validate(newPassword) is { } weakness) return Result.Failure(weakness);

        var user = await _users.GetByIdAsync(userId, ct);
        if (user is null) return Result.Failure("User not found.");
        if (user.Role == Roles.Admin && user.Id != admin.UserId)
            return Result.Failure("Administrators change their own passwords.");

        await SetAsync(user, newPassword, admin.Name, ct);
        return Result.Success("Password reset. The user has been signed out everywhere.");
        }

    private async Task SetAsync(User user, string password, string by, CancellationToken ct)
        {
        var hash = _hasher.HashPassword(user, password);

        await _uow.ExecuteInTransactionAsync(async token =>
        {
            await _users.SetPasswordAsync(user.Id, hash, by, token);
            return true;
        }, ct: ct);

        _logger.LogInformation("Password changed for account {UserId}", user.Id);
        }
    }
