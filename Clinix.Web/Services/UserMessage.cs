using Clinix.Application.Security;
using Clinix.Application.Services;
using Clinix.Domain.Exceptions;
using Clinix.Infrastructure.Services;

namespace Clinix.Web.Services;

/// <summary>
/// Turns an exception into something to show. Only exceptions whose message was
/// written for the user pass through. Everything else, such as a database error,
/// may name servers or tables, so it is logged and replaced.
/// </summary>
public static class UserMessage
    {
    public static string For(Exception ex, ILogger logger)
        {
        if (ex is DomainRuleException or BusinessRuleException or SlotUnavailableException
            or ForbiddenException or InsufficientStockException or KeyNotFoundException)
            return ex.Message;

        logger.LogError(ex, "Unexpected error in a page");
        return "Something went wrong on our side. Please try again.";
        }
    }
