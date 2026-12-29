namespace Clinix.Domain.Exceptions;

/// <summary>
/// A state change the domain does not allow. The message is written for the
/// person using the system, so it is safe to show.
/// </summary>
public sealed class DomainRuleException : InvalidOperationException
    {
    public DomainRuleException(string message) : base(message) { }
    }
