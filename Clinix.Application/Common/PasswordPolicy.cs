namespace Clinix.Application.Common;

/// <summary>One password rule for every account, whoever creates it.</summary>
public static class PasswordPolicy
    {
    public const int MinimumLength = 8;

    /// <summary>Upper bound, so a huge input cannot be used to burn CPU in the hasher.</summary>
    public const int MaximumLength = 128;

    public const string Description =
        "At least 8 characters, with an uppercase letter, a lowercase letter, a number and a symbol.";

    /// <summary>Returns what is wrong with the password, or null when it is acceptable.</summary>
    public static string? Validate(string? password)
        {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumLength)
            return $"Password must be at least {MinimumLength} characters.";
        if (password.Length > MaximumLength)
            return $"Password cannot be longer than {MaximumLength} characters.";
        if (!password.Any(char.IsUpper))
            return "Password must contain at least one uppercase letter.";
        if (!password.Any(char.IsLower))
            return "Password must contain at least one lowercase letter.";
        if (!password.Any(char.IsDigit))
            return "Password must contain at least one number.";
        if (password.All(char.IsLetterOrDigit))
            return "Password must contain at least one symbol.";
        return null;
        }
    }
