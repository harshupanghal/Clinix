namespace Clinix.Application.Common;

/// <summary>
/// The phone number is the login name, so every path that stores or looks one
/// up has to agree on a single canonical form: digits, with an optional leading +.
/// </summary>
public static class PhoneNumbers
    {
    public static string Normalize(string? phone)
        {
        if (string.IsNullOrWhiteSpace(phone)) return string.Empty;

        var trimmed = phone.Trim();
        var digits = new string(trimmed.Where(char.IsAsciiDigit).ToArray());

        if (digits.Length == 0) return string.Empty;
        return trimmed.StartsWith('+') ? "+" + digits : digits;
        }

    /// <summary>True for a normalized number of 10 to 15 digits (the E.164 maximum).</summary>
    public static bool IsValid(string normalized)
        => normalized.TrimStart('+').Length is >= 10 and <= 15;
    }
