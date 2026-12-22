using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace HisobNavo.Api.Hosting;

public static class RateLimits
{
    public const string Auth = "auth";
    public const string Assistant = "assistant";
    public const string Sync = "sync";

    /// <summary>Auth requests per IP per minute; overridable via <c>RateLimiting:AuthPerMinute</c> (tests register many shops from one IP).</summary>
    public static IServiceCollection AddAppRateLimiting(this IServiceCollection services, IConfiguration config)
    {
        var authPerMinute = config.GetValue("RateLimiting:AuthPerMinute", 20);
        return services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (ctx, ct) => new ValueTask(Results.Problem(statusCode: 429, title: "rate_limited",
                extensions: new Dictionary<string, object?> { ["code"] = "rate_limited" }).ExecuteAsync(ctx.HttpContext));

            // Per-IP throttle on credential endpoints; account lockout (5/15 min) is enforced in AuthService.
            o.AddPolicy(Auth, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = authPerMinute, Window = TimeSpan.FromMinutes(1) }));

            o.AddPolicy(Assistant, ctx => RateLimitPartition.GetFixedWindowLimiter(
                UserKey(ctx), _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) }));

            o.AddPolicy(Sync, ctx => RateLimitPartition.GetFixedWindowLimiter(
                UserKey(ctx), _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) }));
        });
    }

    private static string UserKey(HttpContext ctx) =>
        ctx.User.FindFirstValue("sub") ?? ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon";
}
