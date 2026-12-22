using System.Security.Claims;
using HisobNavo.Api.Auth;
using HisobNavo.Application.Abstractions;
using HisobNavo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.JsonWebTokens;

namespace HisobNavo.Api.Hosting;

/// <summary>
/// Resolves the tenant context for each request. Claims only identify the user/shop;
/// role, branch scope and active/blocked state are re-read from the database so that
/// revoking access takes effect immediately instead of after the access token expires.
/// </summary>
public sealed class CurrentUserMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, CurrentUser current, AppDbContext db)
    {
        current.Ip = context.Connection.RemoteIpAddress?.ToString();
        current.UserAgent = context.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? ua : null;

        if (context.User.Identity?.IsAuthenticated == true)
        {
            if (!TryRead(context.User, out var userId, out var shopId))
            {
                await RejectAsync(context);
                return;
            }

            var member = await db.ShopMembers.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.ShopId == shopId && m.UserId == userId && m.IsActive)
                .Where(m => db.Users.Any(u => u.Id == userId && !u.IsBlocked))
                .Select(m => new { m.Role, m.BranchIds })
                .FirstOrDefaultAsync(context.RequestAborted);

            if (member is null)
            {
                await RejectAsync(context);
                return;
            }

            current.Set(userId, shopId, member.Role, member.BranchIds);
        }

        await next(context);
    }

    private static bool TryRead(ClaimsPrincipal principal, out Guid userId, out Guid shopId)
    {
        shopId = Guid.Empty;
        var sub = principal.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? principal.FindFirstValue(ClaimTypes.NameIdentifier);
        return Guid.TryParse(sub, out userId) && Guid.TryParse(principal.FindFirstValue(AppClaims.ShopId), out shopId);
    }

    private static Task RejectAsync(HttpContext context) =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized",
            extensions: new Dictionary<string, object?> { ["code"] = "session_revoked" }).ExecuteAsync(context);
}
