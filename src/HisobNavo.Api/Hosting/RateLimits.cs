using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace HisobNavo.Api.Hosting;

public static class RateLimits
{
    public const string Auth = "auth";
    public const string Assistant = "assistant";
    public const string Sync = "sync";
    public const string Partner = "partner";

    /// <summary>Auth requests per IP per minute; overridable via <c>RateLimiting:AuthPerMinute</c> (tests register many shops from one IP).</summary>
    public static IServiceCollection AddAppRateLimiting(this IServiceCollection services, IConfiguration config)
    {
        var authPerMinute = config.GetValue("RateLimiting:AuthPerMinute", 20);
        var partnerPerMinute = config.GetValue("RateLimiting:PartnerPerMinute", 120);
        var apiPerMinute = config.GetValue("RateLimiting:ApiPerMinute", 600);
        return services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

            // Baseline for the whole private API (per user, or per IP before login) against scripted abuse;
            // generous enough for POS bursts and offline-queue replays. Static files are not limited.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                ctx.Request.Path.StartsWithSegments("/api/v1")
                    ? RateLimitPartition.GetSlidingWindowLimiter("api:" + UserKey(ctx), _ => new SlidingWindowRateLimiterOptions
                    {
                        PermitLimit = apiPerMinute,
                        Window = TimeSpan.FromMinutes(1),
                        SegmentsPerWindow = 6,
                    })
                    : RateLimitPartition.GetNoLimiter("static"));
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

            // Partner API: per client IP, applied before the key is checked so invalid keys are throttled too.
            o.AddPolicy(Partner, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = partnerPerMinute, Window = TimeSpan.FromMinutes(1) }));
        });
    }

    private static string UserKey(HttpContext ctx) =>
        ctx.User.FindFirstValue("sub") ?? ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "anon";
}
