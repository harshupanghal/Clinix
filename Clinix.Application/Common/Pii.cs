namespace Clinix.Application.Common;

/// <summary>
/// Masks personally identifiable information before it reaches a log sink.
///
/// Logs get shipped, aggregated, and retained far longer than anyone intends,
/// so patient contact details must never be written in the clear. Enough of the
/// value is preserved to correlate a support report with a record; not enough to
/// identify or contact the person from the log alone.
/// </summary>
public static class Pii
    {
    /// <summary>Reduces an email to its first character and domain: <c>j***@example.com</c>.</summary>
    public static string Email(string? value)
        {
        if (string.IsNullOrWhiteSpace(value)) return "(none)";

        var at = value.IndexOf('@');
        if (at <= 0) return "(redacted)";

        var local = value[..at];
        var domain = value[(at + 1)..];

        return $"{local[0]}***@{domain}";
        }

    /// <summary>Keeps only the last four digits of a phone number: <c>***0001</c>.</summary>
    public static string Phone(string? value)
        {
        if (string.IsNullOrWhiteSpace(value)) return "(none)";

        var digits = new string(value.Where(char.IsDigit).ToArray());

        return digits.Length <= 4 ? "***" : $"***{digits[^4..]}";
        }

    /// <summary>
    /// Replaces message content with its length. Notification bodies carry
    /// appointment times, doctor names and clinical reasons - never log them.
    /// </summary>
    public static string Content(string? value)
        => string.IsNullOrEmpty(value) ? "(empty)" : $"({value.Length} chars, redacted)";
    }
