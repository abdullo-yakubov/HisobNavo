using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts.Partner;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Partner;

/// <summary>
/// Partner API keys (V6): the owner issues and revokes read-only keys for integrations (accounting, marketplaces).
/// </summary>
public sealed class PartnerKeyService(IAppDbContext db, ICurrentUser current, IClock clock, IAuditWriter audit, IFeatureGate features)
{
    public async Task<IReadOnlyList<ApiKeyDto>> ListAsync(CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        var keys = await db.PartnerApiKeys.AsNoTracking()
            .OrderBy(k => k.RevokedAt != null).ThenByDescending(k => k.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        return keys.Select(ToDto).ToList();
    }

    public async Task<CreatedApiKeyDto> CreateAsync(CreateApiKeyRequest req, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        await features.EnsureFeatureAsync(PlanFeature.PartnerApi, ct);
        if (await db.PartnerApiKeys.CountAsync(k => k.RevokedAt == null, ct) >= PartnerApiKey.MaxActivePerShop)
        {
            throw new DomainException(ErrorCodes.ApiKeyLimitReached);
        }

        var (key, secret) = PartnerApiKey.Issue(current.ShopId, current.UserId, req.Name, clock.UtcNow);
        db.PartnerApiKeys.Add(key);
        audit.Write(AuditActions.ApiKeyCreated, nameof(PartnerApiKey), key.Id, new { key.Name, key.Prefix });
        await db.SaveChangesAsync(ct);
        return new CreatedApiKeyDto(ToDto(key), secret);
    }

    public async Task RevokeAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        var key = await db.PartnerApiKeys.FirstOrDefaultAsync(k => k.Id == id, ct)
            ?? throw DomainException.NotFound(ErrorCodes.ApiKeyNotFound);
        key.Revoke(clock.UtcNow);
        audit.Write(AuditActions.ApiKeyRevoked, nameof(PartnerApiKey), key.Id, new { key.Name, key.Prefix });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Resolves the shop of an active key. Runs before any tenant context exists, hence the explicit filter bypass;
    /// the lookup is by hash only, so timing does not reveal partial matches of the secret.
    /// </summary>
    public async Task<Guid?> AuthenticateAsync(string? secret, CancellationToken ct)
    {
        if (!PartnerApiKey.LooksValid(secret))
        {
            return null;
        }

        var hash = PartnerApiKey.Hash(secret!);
        var key = await db.PartnerApiKeys.IgnoreQueryFilters().FirstOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAt == null, ct);
        if (key is null)
        {
            return null;
        }

        if (key.MarkUsed(clock.UtcNow))
        {
            await db.SaveChangesAsync(ct);
        }

        return key.ShopId;
    }

    private static ApiKeyDto ToDto(PartnerApiKey k) => new(k.Id, k.Name, k.Prefix, k.CreatedAt, k.LastUsedAt, k.RevokedAt);
}

/// <summary>
/// Read-only partner queries. The caller has already resolved the tenant from the API key, so every query is
/// confined to that shop by the global tenant filter.
/// </summary>
public sealed class PartnerQueryService(IAppDbContext db, ICurrentUser current)
{
    public const int MaxPageSize = 500;
    public const int MaxRangeDays = 366;

    public async Task<PartnerPageDto<PartnerProductDto>> ProductsAsync(int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = db.Products.AsNoTracking();
        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(p => p.Name).ThenBy(p => p.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(p => new PartnerProductDto(p.Id, p.Name, p.Sku, p.Barcode, p.Unit, p.SalePrice, p.IsActive,
                db.StockLevels.Where(s => s.ProductId == p.Id).Sum(s => (decimal?)s.Quantity) ?? 0))
            .ToListAsync(ct);
        return new PartnerPageDto<PartnerProductDto>(page, pageSize, total, items);
    }

    public async Task<IReadOnlyList<PartnerStockDto>> StockAsync(Guid? productId, CancellationToken ct)
    {
        var query = db.StockLevels.AsNoTracking();
        if (productId is { } id)
        {
            query = query.Where(s => s.ProductId == id);
        }

        return await query
            .OrderBy(s => s.ProductId).ThenBy(s => s.WarehouseId)
            .Take(5000)
            .Select(s => new PartnerStockDto(s.ProductId, s.WarehouseId, s.Quantity))
            .ToListAsync(ct);
    }

    /// <summary>Sales and returns for local dates [from, to] in the shop's time zone.</summary>
    public async Task<PartnerSalesSummaryDto> SalesSummaryAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from || to.DayNumber - from.DayNumber >= MaxRangeDays)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        var (fromUtc, toUtc) = BusinessClock.ToUtcRange(from, to, BusinessClock.Resolve(shop.TimeZoneId));
        var sales = db.Sales.AsNoTracking().Where(s => s.CreatedAt >= fromUtc && s.CreatedAt < toUtc);
        var count = await sales.CountAsync(ct);
        var revenue = await sales.SumAsync(s => s.Total, ct);
        var returned = await db.SaleReturns.AsNoTracking().Where(r => r.CreatedAt >= fromUtc && r.CreatedAt < toUtc).SumAsync(r => r.Total, ct);
        return new PartnerSalesSummaryDto(from, to, count, revenue, returned, revenue - returned);
    }
}
