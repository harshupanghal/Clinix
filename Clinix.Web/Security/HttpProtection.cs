using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Clinix.Web.Security;

/// <summary>Response headers and request throttling.</summary>
public static class HttpProtection
    {
    // Scripts only from this site, so injected markup cannot run any. Styles stay
    // 'unsafe-inline' because the pages carry their own <style> blocks.
    private const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
        => app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
            headers["Permissions-Policy"] = "geolocation=(), microphone=(), camera=()";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            return next(context);
        });

    /// <summary>
    /// Limits sign-in and sign-up attempts per client address. Together with the
    /// per-account lockout this covers both many guesses at one account and one
    /// guess at many accounts.
    /// </summary>
    public static IServiceCollection AddCredentialRateLimiting(this IServiceCollection services, IConfiguration config)
        {
        var perMinute = config.GetValue("RateLimiting:CredentialAttemptsPerMinute", 20);

        return services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                IsCredentialPost(context.Request)
                    ? RateLimitPartition.GetFixedWindowLimiter(
                        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        _ => new FixedWindowRateLimiterOptions
                            {
                            PermitLimit = perMinute,
                            Window = TimeSpan.FromMinutes(1),
                            QueueLimit = 0
                            })
                    : RateLimitPartition.GetNoLimiter(string.Empty));

            options.OnRejected = async (context, ct) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                context.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
                await context.HttpContext.Response.WriteAsync(
                    "Too many attempts from this address. Please wait a minute and try again.", ct);
            };
        });
        }

    private static bool IsCredentialPost(HttpRequest request)
        => HttpMethods.IsPost(request.Method)
           && (request.Path.StartsWithSegments("/login") || request.Path.StartsWithSegments("/register"));
    }
