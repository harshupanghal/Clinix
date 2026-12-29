namespace Clinix.Application.Interfaces.Functionalities;

/// <summary>
/// A write collided with a unique index. Raised by the unit of work in place of
/// the database provider's own exception, so services can handle it without
/// knowing which database is underneath.
/// </summary>
public sealed class UniqueConstraintException : Exception
    {
    public UniqueConstraintException(Exception inner)
        : base("A record with the same unique value already exists.", inner) { }
    }
