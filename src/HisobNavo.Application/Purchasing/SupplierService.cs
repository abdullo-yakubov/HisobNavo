using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Ledger;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Purchasing;

/// <summary>Suppliers, supplier payments (debt to supplier) and purchase orders. Orders are never sent automatically.</summary>
public sealed class SupplierService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    ILockService locks,
    IDocumentNumberService numbers,
    IFeatureGate features,
    OperationContextFactory contexts)
{
    public async Task<PagedResult<SupplierDto>> ListAsync(string? search, bool archived, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.SuppliersView);
        var query = db.Suppliers.AsNoTracking().Where(s => s.IsArchived == archived);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(s => s.Name.ToLower().Contains(term) || (s.Phone != null && s.Phone.Contains(term)));
        }

        return await query.OrderByDescending(s => s.Balance).ThenBy(s => s.Name)
            .Select(s => new SupplierDto(s.Id, s.Name, s.Phone, s.PaymentTermDays, s.Note, s.Balance, s.LastOperationAt, s.IsArchived))
            .ToPagedAsync(page, pageSize, ct);
    }

    public async Task<SupplierDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SuppliersView);
        var s = await db.Suppliers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
        return ToDto(s);
    }

    public async Task<SupplierDto> CreateAsync(SaveSupplierRequest req, CancellationToken ct)
    {
        current.Require(Permission.SuppliersManage);
        await features.EnsureFeatureAsync(PlanFeature.Suppliers, ct);
        var supplier = new Supplier(current.ShopId, req.Name, req.Phone, req.PaymentTermDays, req.Note, clock.UtcNow);
        db.Suppliers.Add(supplier);
        await db.SaveChangesAsync(ct);
        return ToDto(supplier);
    }

    public async Task<SupplierDto> UpdateAsync(Guid id, SaveSupplierRequest req, CancellationToken ct)
    {
        current.Require(Permission.SuppliersManage);
        var supplier = await db.Suppliers.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
        supplier.Update(req.Name, req.Phone, req.PaymentTermDays, req.Note);
        await db.SaveChangesAsync(ct);
        return ToDto(supplier);
    }

    public async Task ArchiveAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SuppliersManage);
        var supplier = await db.Suppliers.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
        supplier.Archive();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Pays the supplier from a money account; reduces the debt to the supplier.</summary>
    public async Task<(OperationDto Operation, bool Created)> PayAsync(Guid supplierId, SupplierPaymentRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.SupplierPayments);
        AccessExtensions.RequireKey(idempotencyKey);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var replay = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct);
        if (replay is not null)
        {
            if (replay.Type != OperationType.SupplierPayment || replay.SupplierId != supplierId)
            {
                throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            }

            return (await MapAsync(replay, shop.SellerReversalWindowHours, ct), false);
        }

        var account = await db.MoneyAccounts.FirstOrDefaultAsync(a => a.Id == req.MoneyAccountId && a.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        current.RequireBranch(account.BranchId);
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            var supplier = await locks.SupplierForUpdateAsync(current.ShopId, supplierId, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
            var ctx = await contexts.CreateAsync(idempotencyKey, account.BranchId, req.Comment, ct);
            var op = Operation.SupplierPayment(ctx, supplier.Id, account.Id, req.Amount);
            supplier.ApplyDebtDelta(op.SupplierDebtDelta, clock.UtcNow);
            db.Operations.Add(op);
            audit.Write(AuditActions.OperationCreated, nameof(Operation), op.Id, new { Type = op.Type.ToString(), op.Amount, SupplierId = supplier.Id });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await MapAsync(op, shop.SellerReversalWindowHours, ct), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            replay = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.IdempotencyKey == idempotencyKey, ct) ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return (await MapAsync(replay, shop.SellerReversalWindowHours, ct), false);
        }
    }

    public async Task<PagedResult<OperationDto>> HistoryAsync(Guid supplierId, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.SuppliersView);
        if (!await db.Suppliers.AnyAsync(s => s.Id == supplierId, ct))
        {
            throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        var paged = await db.Operations.AsNoTracking().Where(o => o.SupplierId == supplierId)
            .OrderByDescending(o => o.CreatedAt).ToPagedAsync(page, pageSize, ct);
        var items = await OperationMapper.ToDtosAsync(db, current, paged.Items, shop.SellerReversalWindowHours, clock.UtcNow, ct);
        return new PagedResult<OperationDto>(items, paged.Total, paged.Page, paged.PageSize);
    }

    public async Task<PagedResult<PurchaseOrderDto>> OrdersAsync(Guid? supplierId, string? status, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.SuppliersView);
        var query = db.PurchaseOrders.AsNoTracking().Include(p => p.Lines).AsQueryable();
        if (supplierId is { } sid)
        {
            query = query.Where(p => p.SupplierId == sid);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            var st = EnumParse.Parse<PurchaseOrderStatus>(status);
            query = query.Where(p => p.Status == st);
        }

        var paged = await query.OrderByDescending(p => p.CreatedAt).ToPagedAsync(page, pageSize, ct);
        return new PagedResult<PurchaseOrderDto>(await ToDtosAsync(paged.Items, ct), paged.Total, paged.Page, paged.PageSize);
    }

    public async Task<PurchaseOrderDto> OrderAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SuppliersView);
        var order = await db.PurchaseOrders.AsNoTracking().Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.PurchaseOrderNotFound);
        return (await ToDtosAsync([order], ct))[0];
    }

    /// <summary>Creates a draft purchase order. <paramref name="createdByAssistant"/> marks drafts confirmed from the AI assistant.</summary>
    public async Task<PurchaseOrderDto> CreateOrderAsync(SavePurchaseOrderRequest req, bool createdByAssistant, CancellationToken ct)
    {
        current.Require(Permission.PurchasesManage);
        await features.EnsureFeatureAsync(PlanFeature.Suppliers, ct);
        await ValidateOrderAsync(req, ct);
        var number = await numbers.NextAsync(current.ShopId, DocumentKinds.PurchaseOrder, ct);
        var order = new PurchaseOrder(current.ShopId, number, req.SupplierId, req.WarehouseId, req.ExpectedDate, req.Note, createdByAssistant, current.UserId, clock.UtcNow);
        order.SetLines(req.Lines.Select(l => (l.ProductId, l.Quantity, l.UnitCost)));
        db.PurchaseOrders.Add(order);
        if (createdByAssistant)
        {
            audit.Write(AuditActions.AssistantPurchaseDraft, nameof(PurchaseOrder), order.Id, new { order.Number, order.Total });
        }

        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([order], ct))[0];
    }

    public async Task<PurchaseOrderDto> UpdateOrderAsync(Guid id, SavePurchaseOrderRequest req, CancellationToken ct)
    {
        current.Require(Permission.PurchasesManage);
        var order = await db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.PurchaseOrderNotFound);
        if (order.SupplierId != req.SupplierId || order.WarehouseId != req.WarehouseId)
        {
            throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
        }

        await ValidateOrderAsync(req, ct);
        order.SetLines(req.Lines.Select(l => (l.ProductId, l.Quantity, l.UnitCost)));
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([order], ct))[0];
    }

    public async Task<PurchaseOrderDto> ConfirmOrderAsync(Guid id, CancellationToken ct) => await TransitionAsync(id, o => o.Confirm(), ct);

    public async Task<PurchaseOrderDto> CancelOrderAsync(Guid id, CancellationToken ct) => await TransitionAsync(id, o => o.Cancel(), ct);

    private async Task<PurchaseOrderDto> TransitionAsync(Guid id, Action<PurchaseOrder> action, CancellationToken ct)
    {
        current.Require(Permission.PurchasesManage);
        var order = await db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.PurchaseOrderNotFound);
        action(order);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([order], ct))[0];
    }

    private async Task ValidateOrderAsync(SavePurchaseOrderRequest req, CancellationToken ct)
    {
        if (!await db.Suppliers.AnyAsync(s => s.Id == req.SupplierId && !s.IsArchived, ct))
        {
            throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
        }

        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => w.Id == req.WarehouseId && w.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
        current.RequireBranch(warehouse.BranchId);
        var ids = (req.Lines ?? []).Select(l => l.ProductId).Distinct().ToList();
        if (await db.Products.CountAsync(p => ids.Contains(p.Id), ct) != ids.Count)
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }
    }

    private async Task<List<PurchaseOrderDto>> ToDtosAsync(IReadOnlyList<PurchaseOrder> orders, CancellationToken ct)
    {
        var supplierIds = orders.Select(o => o.SupplierId).Distinct().ToList();
        var productIds = orders.SelectMany(o => o.Lines).Select(l => l.ProductId).Distinct().ToList();
        var suppliers = await db.Suppliers.Where(s => supplierIds.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return orders.Select(o => new PurchaseOrderDto(o.Id, o.Number, o.SupplierId, suppliers.GetValueOrDefault(o.SupplierId), o.WarehouseId, o.Status.ToString(),
            o.ExpectedDate, o.Note, o.Total, o.CreatedByAssistant, o.CreatedAt,
            o.Lines.Select(l => new PurchaseOrderLineDto(l.ProductId, products.GetValueOrDefault(l.ProductId) ?? string.Empty, l.Quantity, l.ReceivedQuantity, l.UnitCost)).ToList())).ToList();
    }

    private async Task<OperationDto> MapAsync(Operation op, int windowHours, CancellationToken ct) =>
        (await OperationMapper.ToDtosAsync(db, current, [op], windowHours, clock.UtcNow, ct))[0];

    private static SupplierDto ToDto(Supplier s) => new(s.Id, s.Name, s.Phone, s.PaymentTermDays, s.Note, s.Balance, s.LastOperationAt, s.IsArchived);
}
