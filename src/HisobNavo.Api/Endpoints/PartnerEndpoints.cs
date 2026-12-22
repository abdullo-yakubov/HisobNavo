using HisobNavo.Api.Hosting;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Partner;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Platform;

namespace HisobNavo.Api.Endpoints;

/// <summary>
/// Read-only partner API (V6). Authenticated by the <c>X-Api-Key</c> header instead of a user JWT; the key
/// determines the tenant. Only GET routes exist, so a key can never change shop data.
/// </summary>
public static class PartnerEndpoints
{
    public const string ApiKeyHeader = "X-Api-Key";

    public static IEndpointRouteBuilder MapPartnerApi(this IEndpointRouteBuilder app)
    {
        var p = app.MapGroup("/api/partner/v1")
            .WithTags("Partner API")
            .AllowAnonymous()
            .RequireRateLimiting(RateLimits.Partner)
            .AddEndpointFilter(AuthenticateAsync);

        p.MapGet("/products", async (int? page, int? pageSize, PartnerQueryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ProductsAsync(page ?? 1, pageSize ?? 100, ct)));
        p.MapGet("/stock", async (Guid? productId, PartnerQueryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.StockAsync(productId, ct)));
        p.MapGet("/sales/summary", async (DateOnly from, DateOnly to, PartnerQueryService s, CancellationToken ct) =>
            TypedResults.Ok(await s.SalesSummaryAsync(from, to, ct)));
        return app;
    }

    private static async ValueTask<object?> AuthenticateAsync(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        var services = http.RequestServices;
        var shopId = await services.GetRequiredService<PartnerKeyService>()
            .AuthenticateAsync(http.Request.Headers[ApiKeyHeader].ToString(), http.RequestAborted);
        if (shopId is not { } id)
        {
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized",
                extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.ApiKeyInvalid });
        }

        // A key acts as the shop itself (no user): tenant filters apply, permissions are empty.
        services.GetRequiredService<CurrentUser>().SetSystemForShop(id);
        await services.GetRequiredService<IFeatureGate>().EnsureFeatureAsync(PlanFeature.PartnerApi, http.RequestAborted);
        return await next(ctx);
    }
}
