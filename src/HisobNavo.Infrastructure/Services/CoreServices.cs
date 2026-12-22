using System.Text.Json;
using HisobNavo.Application.Abstractions;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Infrastructure.Services;

/// <summary>
/// Pessimistic row locks (SELECT ... FOR UPDATE) inside the caller's transaction.
/// Global lock order: sale → customer/supplier → stock (by product id) → lots, which prevents deadlocks.
/// Tenant isolation is enforced explicitly by shop_id in every statement.
/// </summary>
internal sealed class LockService(AppDbContext db) : ILockService
{
    public async Task<Customer?> CustomerForUpdateAsync(Guid shopId, Guid customerId, CancellationToken ct) =>
        (await db.Customers.FromSql($"SELECT *, xmin FROM customers WHERE id = {customerId} AND shop_id = {shopId} FOR UPDATE")
            .IgnoreQueryFilters().ToListAsync(ct)).SingleOrDefault();

    public async Task<Supplier?> SupplierForUpdateAsync(Guid shopId, Guid supplierId, CancellationToken ct) =>
        (await db.Suppliers.FromSql($"SELECT *, xmin FROM suppliers WHERE id = {supplierId} AND shop_id = {shopId} FOR UPDATE")
            .IgnoreQueryFilters().ToListAsync(ct)).SingleOrDefault();

    public async Task LockSaleAsync(Guid shopId, Guid saleId, CancellationToken ct) =>
        await db.Database.ExecuteSqlAsync($"SELECT id FROM sales WHERE id = {saleId} AND shop_id = {shopId} FOR UPDATE", ct);

    public async Task<IReadOnlyDictionary<Guid, StockLevel>> StockForUpdateAsync(Guid shopId, Guid warehouseId, IEnumerable<Guid> productIds, CancellationToken ct)
    {
        var ids = productIds.Distinct().Order().ToArray();
        if (ids.Length == 0)
        {
            return new Dictionary<Guid, StockLevel>();
        }

        // Missing rows are created first so that every product row can be locked (no phantom inserts).
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO stock_levels (shop_id, warehouse_id, product_id, quantity)
             SELECT {shopId}, {warehouseId}, p, 0 FROM unnest({ids}) AS p
             ON CONFLICT (warehouse_id, product_id) DO NOTHING
             """,
            ct);

        var rows = await db.StockLevels
            .FromSql($"SELECT *, xmin FROM stock_levels WHERE shop_id = {shopId} AND warehouse_id = {warehouseId} AND product_id = ANY({ids}) ORDER BY product_id FOR UPDATE")
            .IgnoreQueryFilters()
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.ProductId);
    }

    public async Task<IReadOnlyList<StockLot>> LotsForUpdateAsync(Guid shopId, Guid warehouseId, IEnumerable<Guid> productIds, CancellationToken ct)
    {
        var ids = productIds.Distinct().Order().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return await db.StockLots
            .FromSql($"""
                      SELECT * FROM stock_lots
                      WHERE shop_id = {shopId} AND warehouse_id = {warehouseId} AND product_id = ANY({ids}) AND remaining > 0
                      ORDER BY product_id, expiry_date NULLS LAST, received_at, id
                      FOR UPDATE
                      """)
            .IgnoreQueryFilters()
            .ToListAsync(ct);
    }
}

/// <summary>Gap-tolerant, race-free document numbering via an atomic upsert on (shop_id, kind).</summary>
internal sealed class DocumentNumberService(AppDbContext db) : IDocumentNumberService
{
    public async Task<string> NextAsync(Guid shopId, string kind, CancellationToken ct)
    {
        var next = await db.Database.SqlQuery<long>(
                $"""
                 INSERT INTO document_counters (shop_id, kind, last_number) VALUES ({shopId}, {kind}, 1)
                 ON CONFLICT (shop_id, kind) DO UPDATE SET last_number = document_counters.last_number + 1
                 RETURNING last_number AS "Value"
                 """)
            .ToListAsync(ct);
        return $"{kind}-{next.Single():D6}";
    }
}

/// <summary>Appends audit rows to the current unit of work; they are committed together with the business change.</summary>
internal sealed class AuditWriter(AppDbContext db, ICurrentUser current, IClock clock) : IAuditWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public void Write(string action, string entityType, Guid? entityId, object? data = null, Guid? shopId = null)
    {
        var effectiveShop = shopId ?? (current.ShopId == Guid.Empty ? null : current.ShopId);
        Guid? userId = current.IsAuthenticated && current.UserId != Guid.Empty ? current.UserId : null;
        var payload = data is null ? null : JsonSerializer.Serialize(data, Json);
        db.AuditLogs.Add(new AuditLog(effectiveShop, userId, action, entityType, entityId, payload, current.Ip, current.UserAgent, clock.UtcNow));
    }
}

/// <summary>Plan enforcement on the server (UI hints are never trusted). Shops without a subscription run on Pilot.</summary>
internal sealed class FeatureGate(AppDbContext db, ICurrentUser current, IClock clock) : IFeatureGate
{
    private PlanCode? _cached;

    public async Task<PlanCode> GetEffectivePlanAsync(Guid shopId, CancellationToken ct)
    {
        if (_cached is { } cached && shopId == current.ShopId)
        {
            return cached;
        }

        var sub = await db.Subscriptions.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.ShopId == shopId, ct);
        var plan = sub?.EffectivePlan(clock.UtcNow) ?? PlanCode.Pilot;
        if (shopId == current.ShopId)
        {
            _cached = plan;
        }

        return plan;
    }

    public async Task<bool> HasFeatureAsync(PlanFeature feature, CancellationToken ct) =>
        PlanCatalog.Get(await GetEffectivePlanAsync(current.ShopId, ct)).Features.Contains(feature);

    public async Task EnsureFeatureAsync(PlanFeature feature, CancellationToken ct)
    {
        if (!await HasFeatureAsync(feature, ct))
        {
            throw new DomainException(ErrorCodes.PlanFeatureUnavailable, DomainErrorKind.PlanLimit, new Dictionary<string, object?> { ["feature"] = feature.ToString() });
        }
    }

    public async Task EnsureSellerLimitAsync(CancellationToken ct)
    {
        var plan = PlanCatalog.Get(await GetEffectivePlanAsync(current.ShopId, ct));
        if (plan.MaxSellers is { } max
            && await db.ShopMembers.CountAsync(m => m.ShopId == current.ShopId && m.IsActive && m.Role != ShopRole.Owner, ct) >= max)
        {
            throw Limit("sellers", max);
        }
    }

    public async Task EnsureBranchLimitAsync(CancellationToken ct)
    {
        var plan = PlanCatalog.Get(await GetEffectivePlanAsync(current.ShopId, ct));
        if (plan.MaxBranches is { } max && await db.Branches.CountAsync(b => b.ShopId == current.ShopId && b.IsActive, ct) >= max)
        {
            throw Limit("branches", max);
        }
    }

    public async Task EnsureProductLimitAsync(int adding, CancellationToken ct)
    {
        var plan = PlanCatalog.Get(await GetEffectivePlanAsync(current.ShopId, ct));
        if (plan.MaxProducts is { } max && await db.Products.CountAsync(p => p.ShopId == current.ShopId && p.IsActive, ct) + adding > max)
        {
            throw Limit("products", max);
        }
    }

    private static DomainException Limit(string resource, int max) =>
        new(ErrorCodes.PlanLimitReached, DomainErrorKind.PlanLimit, new Dictionary<string, object?> { ["resource"] = resource, ["limit"] = max });
}
