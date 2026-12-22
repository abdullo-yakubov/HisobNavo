using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Ledger;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Inventory;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Inventory;

/// <summary>Stock: levels, goods receipts (lots, moving average, supplier debt), write-offs, counts, supplier returns, transfers.</summary>
public sealed class InventoryService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    ILockService locks,
    IDocumentNumberService numbers,
    IFeatureGate features,
    OperationContextFactory contexts)
{
    public async Task<PagedResult<StockItemDto>> StockAsync(Guid? warehouseId, string? search, bool lowOnly, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var canSeeCost = current.Has(Permission.ReportsFull) || current.Has(Permission.PurchasesManage);
        var query = from s in db.StockLevels.AsNoTracking()
                    join p in db.Products on s.ProductId equals p.Id
                    join w in db.Warehouses on s.WarehouseId equals w.Id
                    where p.IsActive
                    select new { s, p, w };
        if (warehouseId is { } wid)
        {
            query = query.Where(x => x.s.WarehouseId == wid);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            query = query.Where(x => x.p.Name.ToLower().Contains(term) || (x.p.Sku != null && x.p.Sku.ToLower().Contains(term)) || x.p.Barcode == search.Trim());
        }

        if (lowOnly)
        {
            query = query.Where(x => x.p.MinStock > 0 && x.s.Quantity <= x.p.MinStock);
        }

        return await query.OrderBy(x => x.p.Name)
            .Select(x => new StockItemDto(x.p.Id, x.p.Name, x.p.Sku, x.p.Unit, x.w.Id, x.w.Name, x.s.Quantity, x.p.MinStock,
                canSeeCost ? x.p.AverageCost : null, canSeeCost && x.p.CostReliable ? Math.Round(x.s.Quantity * x.p.AverageCost, 2) : null,
                x.p.MinStock > 0 && x.s.Quantity <= x.p.MinStock))
            .ToPagedAsync(page, pageSize, ct);
    }

    public async Task<IReadOnlyList<ExpiringLotDto>> ExpiringAsync(int days, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var today = BusinessClock.LocalDate(clock.UtcNow, BusinessClock.Resolve(shop.TimeZoneId));
        var limit = today.AddDays(Math.Clamp(days, 0, 365));
        var rows = await (from l in db.StockLots.AsNoTracking()
                          join p in db.Products on l.ProductId equals p.Id
                          where l.Remaining > 0 && l.ExpiryDate != null && l.ExpiryDate <= limit
                          orderby l.ExpiryDate
                          select new { l.Id, l.ProductId, p.Name, l.WarehouseId, l.Remaining, Expiry = l.ExpiryDate!.Value }).Take(500).ToListAsync(ct);
        return rows.Select(r => new ExpiringLotDto(r.Id, r.ProductId, r.Name, r.WarehouseId, r.Remaining, r.Expiry, r.Expiry.DayNumber - today.DayNumber)).ToList();
    }

    public async Task<PagedResult<MovementDto>> MovementsAsync(Guid? productId, Guid? warehouseId, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var query = db.StockMovements.AsNoTracking();
        if (productId is { } pid)
        {
            query = query.Where(m => m.ProductId == pid);
        }

        if (warehouseId is { } wid)
        {
            query = query.Where(m => m.WarehouseId == wid);
        }

        return await (from m in query
                      join p in db.Products on m.ProductId equals p.Id
                      orderby m.CreatedAt descending
                      select new MovementDto(m.Id, m.ProductId, p.Name, m.WarehouseId, m.Type.ToString(), m.QuantityDelta, m.UnitCost, m.DocumentId, m.CreatedAt))
            .ToPagedAsync(page, pageSize, ct);
    }

    public async Task<(GoodsReceiptDto Receipt, bool Created)> ReceiveAsync(CreateGoodsReceiptRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.StockManage);
        await features.EnsureFeatureAsync(PlanFeature.Inventory, ct);
        AccessExtensions.RequireKey(idempotencyKey);
        var existing = await db.GoodsReceipts.AsNoTracking().FirstOrDefaultAsync(g => g.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return (await ToDtoAsync(existing, ct), false);
        }

        if (req.Lines is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.StockDocumentEmpty);
        }

        if (req.PaidAmount > 0 && (req.SupplierId is null || req.MoneyAccountId is null))
        {
            throw new DomainException(req.SupplierId is null ? ErrorCodes.SupplierNotFound : ErrorCodes.AccountNotFound);
        }

        if (req.SupplierId is not null || req.PaidAmount > 0)
        {
            current.Require(Permission.PurchasesManage);
        }

        var warehouse = await ActiveWarehouseAsync(req.WarehouseId, ct);
        var productIds = req.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        if (products.Count != productIds.Count)
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }

        MoneyAccount? account = null;
        if (req.PaidAmount > 0)
        {
            current.Require(Permission.SupplierPayments);
            account = await db.MoneyAccounts.FirstOrDefaultAsync(a => a.Id == req.MoneyAccountId && a.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        }

        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            Supplier? supplier = null;
            if (req.SupplierId is { } sid)
            {
                supplier = await locks.SupplierForUpdateAsync(current.ShopId, sid, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
            }

            PurchaseOrder? order = null;
            if (req.PurchaseOrderId is { } poId)
            {
                order = await db.PurchaseOrders.Include(p => p.Lines).FirstOrDefaultAsync(p => p.Id == poId, ct) ?? throw DomainException.NotFound(ErrorCodes.PurchaseOrderNotFound);
                if (order.SupplierId != req.SupplierId)
                {
                    throw DomainException.Conflict(ErrorCodes.PurchaseOrderStateInvalid);
                }
            }

            var now = clock.UtcNow;
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.GoodsReceipt, ct);
            var grn = new GoodsReceipt(current.ShopId, number, warehouse.Id, supplier?.Id, order?.Id, req.SupplierInvoiceNo, req.Note, current.UserId, now, idempotencyKey);

            // On-hand across all warehouses before the receipt (moving average is per product).
            var onHand = await db.StockLevels.Where(s => productIds.Contains(s.ProductId)).GroupBy(s => s.ProductId)
                .Select(g => new { g.Key, Qty = g.Sum(s => s.Quantity) }).ToDictionaryAsync(x => x.Key, x => x.Qty, ct);
            var stock = await locks.StockForUpdateAsync(current.ShopId, warehouse.Id, productIds, ct);
            foreach (var line in req.Lines)
            {
                var product = products[line.ProductId];
                var grnLine = grn.AddLine(product.Id, line.Quantity, line.UnitCost, line.ExpiryDate, line.LotNumber);
                order?.RegisterReceipt(product.Id, grnLine.Quantity);

                var before = onHand.GetValueOrDefault(product.Id);
                var purchaseHistory = product.ApplyReceipt(before, grnLine.Quantity, grnLine.UnitCost, current.UserId, now);
                if (purchaseHistory is not null)
                {
                    db.ProductPriceHistory.Add(purchaseHistory);
                }

                if (line.NewSalePrice is { } newPrice && product.ChangeSalePrice(newPrice, current.UserId, now) is { } saleHistory)
                {
                    db.ProductPriceHistory.Add(saleHistory);
                    audit.Write(AuditActions.PriceChanged, nameof(Product), product.Id, new { saleHistory.OldPrice, saleHistory.NewPrice });
                }

                onHand[product.Id] = before + grnLine.Quantity;
                stock[product.Id].Increase(grnLine.Quantity);
                var lot = new StockLot(current.ShopId, warehouse.Id, product.Id, grnLine.Quantity, grnLine.UnitCost, grnLine.ExpiryDate, grnLine.LotNumber, grn.Id, now);
                db.StockLots.Add(lot);
                db.StockMovements.Add(new StockMovement(current.ShopId, warehouse.Id, product.Id, StockMovementType.Receipt, grnLine.Quantity, grnLine.UnitCost, grn.Id, lot.Id, current.UserId, now));
            }

            grn.SetPaid(req.PaidAmount);
            if (supplier is not null)
            {
                var ctx = await contexts.CreateAsync(idempotencyKey, warehouse.BranchId, req.Note, ct);
                var purchase = Operation.SupplierPurchase(ctx, supplier.Id, grn.Id, grn.Total);
                supplier.ApplyDebtDelta(purchase.SupplierDebtDelta, now);
                db.Operations.Add(purchase);
                if (req.PaidAmount > 0)
                {
                    var payment = Operation.SupplierPayment(ctx with { IdempotencyKey = Operation.DeriveKey(idempotencyKey) }, supplier.Id, account!.Id, req.PaidAmount);
                    supplier.ApplyDebtDelta(payment.SupplierDebtDelta, now);
                    db.Operations.Add(payment);
                }
            }

            db.GoodsReceipts.Add(grn);
            audit.Write(AuditActions.StockDocument, nameof(GoodsReceipt), grn.Id, new { grn.Number, grn.Total, grn.PaidAmount, grn.SupplierId });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await ToDtoAsync(grn, ct), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var replay = await db.GoodsReceipts.AsNoTracking().FirstOrDefaultAsync(g => g.IdempotencyKey == idempotencyKey, ct) ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return (await ToDtoAsync(replay, ct), false);
        }
    }

    public async Task<PagedResult<GoodsReceiptDto>> ReceiptsAsync(Guid? supplierId, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var query = db.GoodsReceipts.AsNoTracking();
        if (supplierId is { } sid)
        {
            query = query.Where(g => g.SupplierId == sid);
        }

        return await (from g in query
                      join s in db.Suppliers on g.SupplierId equals s.Id into ss
                      from s in ss.DefaultIfEmpty()
                      orderby g.CreatedAt descending
                      select new GoodsReceiptDto(g.Id, g.Number, g.WarehouseId, g.SupplierId, s != null ? s.Name : null, g.Total, g.PaidAmount, g.CreatedAt, g.Lines.Count))
            .ToPagedAsync(page, pageSize, ct);
    }

    /// <summary>Write-off, inventory count, supplier return or opening stock.</summary>
    public async Task<(StockDocumentDto Document, bool Created)> DocumentAsync(CreateStockDocumentRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.StockManage);
        await features.EnsureFeatureAsync(PlanFeature.Inventory, ct);
        AccessExtensions.RequireKey(idempotencyKey);
        var kind = EnumParse.Parse<StockDocumentKind>(req.Kind);
        var existing = await db.StockDocuments.AsNoTracking().Include(d => d.Lines).FirstOrDefaultAsync(d => d.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return (await ToDtoAsync(existing, ct), false);
        }

        if (req.Lines is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.StockDocumentEmpty);
        }

        if (kind == StockDocumentKind.SupplierReturn)
        {
            current.Require(Permission.PurchasesManage);
        }

        var warehouse = await ActiveWarehouseAsync(req.WarehouseId, ct);
        var productIds = req.Lines.Select(l => l.ProductId).Distinct().ToList();
        if (kind == StockDocumentKind.InventoryCount && productIds.Count != req.Lines.Count)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        if (products.Count != productIds.Count)
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }

        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            Supplier? supplier = null;
            if (kind == StockDocumentKind.SupplierReturn)
            {
                supplier = req.SupplierId is { } sid
                    ? await locks.SupplierForUpdateAsync(current.ShopId, sid, ct) ?? throw DomainException.NotFound(ErrorCodes.SupplierNotFound)
                    : throw DomainException.NotFound(ErrorCodes.SupplierNotFound);
            }

            var now = clock.UtcNow;
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.StockDocument, ct);
            var doc = new StockDocument(current.ShopId, number, kind, warehouse.Id, supplier?.Id, req.Reason, current.UserId, now, idempotencyKey);
            var stock = await locks.StockForUpdateAsync(current.ShopId, warehouse.Id, productIds, ct);
            var lots = await locks.LotsForUpdateAsync(current.ShopId, warehouse.Id, productIds, ct);
            foreach (var line in req.Lines)
            {
                var product = products[line.ProductId];
                var level = stock[product.Id];
                switch (kind)
                {
                    case StockDocumentKind.WriteOff:
                    case StockDocumentKind.SupplierReturn:
                    {
                        level.Decrease(Quantity.EnsurePositive(line.Quantity), allowNegative: false);
                        var cost = TakeFromLots(doc.Id, warehouse.Id, product, lots, line.Quantity,
                            kind == StockDocumentKind.WriteOff ? StockMovementType.WriteOff : StockMovementType.SupplierReturn, now);
                        doc.AddLine(product.Id, -line.Quantity, cost);
                        break;
                    }

                    case StockDocumentKind.InventoryCount:
                    {
                        var system = level.Quantity;
                        var delta = StockDocument.CountDelta(system, line.Quantity);
                        var cost = product.AverageCost;
                        if (delta < 0)
                        {
                            cost = TakeFromLots(doc.Id, warehouse.Id, product, lots, -delta, StockMovementType.InventoryAdjustment, now);
                        }
                        else if (delta > 0)
                        {
                            AddLot(doc.Id, warehouse.Id, product.Id, delta, cost, StockMovementType.InventoryAdjustment, now);
                        }

                        level.Adjust(delta);
                        doc.AddLine(product.Id, delta, cost, system, line.Quantity);
                        break;
                    }

                    default:
                    {
                        var qty = Quantity.EnsurePositive(line.Quantity);
                        var cost = product.CostReliable ? product.AverageCost : product.LastPurchasePrice ?? 0m;
                        level.Increase(qty);
                        AddLot(doc.Id, warehouse.Id, product.Id, qty, cost, StockMovementType.Opening, now);
                        doc.AddLine(product.Id, qty, cost);
                        break;
                    }
                }
            }

            if (supplier is not null)
            {
                var amount = Money.Round(-doc.TotalCost);
                if (amount > 0)
                {
                    var ctx = await contexts.CreateAsync(idempotencyKey, warehouse.BranchId, doc.Reason, ct);
                    var op = Operation.SupplierReturn(ctx, supplier.Id, amount);
                    supplier.ApplyDebtDelta(op.SupplierDebtDelta, now);
                    db.Operations.Add(op);
                }
            }

            db.StockDocuments.Add(doc);
            audit.Write(AuditActions.StockDocument, nameof(StockDocument), doc.Id, new { doc.Number, Kind = doc.Kind.ToString(), doc.TotalCost, doc.Reason });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await ToDtoAsync(doc, ct), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var replay = await db.StockDocuments.AsNoTracking().Include(d => d.Lines).FirstOrDefaultAsync(d => d.IdempotencyKey == idempotencyKey, ct)
                ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return (await ToDtoAsync(replay, ct), false);
        }
    }

    public async Task<PagedResult<StockDocumentDto>> DocumentsAsync(string? kind, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var query = db.StockDocuments.AsNoTracking().Include(d => d.Lines).AsQueryable();
        if (!string.IsNullOrWhiteSpace(kind))
        {
            var k = EnumParse.Parse<StockDocumentKind>(kind);
            query = query.Where(d => d.Kind == k);
        }

        var paged = await query.OrderByDescending(d => d.CreatedAt).ToPagedAsync(page, pageSize, ct);
        var items = new List<StockDocumentDto>();
        foreach (var d in paged.Items)
        {
            items.Add(await ToDtoAsync(d, ct));
        }

        return new PagedResult<StockDocumentDto>(items, paged.Total, paged.Page, paged.PageSize);
    }

    public async Task<(TransferDto Transfer, bool Created)> SendTransferAsync(CreateTransferRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.StockManage);
        await features.EnsureFeatureAsync(PlanFeature.Inventory, ct);
        AccessExtensions.RequireKey(idempotencyKey);
        var existing = await db.StockTransfers.AsNoTracking().Include(t => t.Lines).FirstOrDefaultAsync(t => t.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return (ToDto(existing), false);
        }

        if (req.Lines is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.StockDocumentEmpty);
        }

        var from = await ActiveWarehouseAsync(req.FromWarehouseId, ct);
        var to = await db.Warehouses.FirstOrDefaultAsync(w => w.Id == req.ToWarehouseId && w.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
        var productIds = req.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Products.Where(p => productIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
        if (products.Count != productIds.Count)
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }

        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            var now = clock.UtcNow;
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.StockTransfer, ct);
            var transfer = new StockTransfer(current.ShopId, number, from.Id, to.Id, req.Note, current.UserId, now, idempotencyKey);
            var stock = await locks.StockForUpdateAsync(current.ShopId, from.Id, productIds, ct);
            var lots = await locks.LotsForUpdateAsync(current.ShopId, from.Id, productIds, ct);
            var lotById = lots.ToDictionary(l => l.Id);
            foreach (var line in req.Lines)
            {
                var product = products[line.ProductId];
                stock[product.Id].Decrease(Quantity.EnsurePositive(line.Quantity), allowNegative: false);
                var (allocations, shortage) = FefoAllocator.Allocate(lots.Where(l => l.ProductId == product.Id), line.Quantity);
                foreach (var a in allocations)
                {
                    transfer.AddLine(product.Id, a.Quantity, a.UnitCost, lotById[a.LotId].ExpiryDate);
                    db.StockMovements.Add(new StockMovement(current.ShopId, from.Id, product.Id, StockMovementType.TransferOut, -a.Quantity, a.UnitCost, transfer.Id, a.LotId, current.UserId, now));
                }

                if (shortage > 0)
                {
                    transfer.AddLine(product.Id, shortage, product.AverageCost);
                    db.StockMovements.Add(new StockMovement(current.ShopId, from.Id, product.Id, StockMovementType.TransferOut, -shortage, product.AverageCost, transfer.Id, null, current.UserId, now));
                }
            }

            db.StockTransfers.Add(transfer);
            audit.Write(AuditActions.StockDocument, nameof(StockTransfer), transfer.Id, new { transfer.Number, From = from.Id, To = to.Id });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (ToDto(transfer), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var replay = await db.StockTransfers.AsNoTracking().Include(t => t.Lines).FirstOrDefaultAsync(t => t.IdempotencyKey == idempotencyKey, ct)
                ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return (ToDto(replay), false);
        }
    }

    public async Task<TransferDto> ReceiveTransferAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.StockManage);
        await using var tx = await db.BeginTransactionAsync(ct);
        var transfer = await db.StockTransfers.Include(t => t.Lines).FirstOrDefaultAsync(t => t.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
        var to = await ActiveWarehouseAsync(transfer.ToWarehouseId, ct);
        var now = clock.UtcNow;
        transfer.MarkReceived(current.UserId, now);
        var stock = await locks.StockForUpdateAsync(current.ShopId, to.Id, transfer.Lines.Select(l => l.ProductId).Distinct(), ct);
        foreach (var line in transfer.Lines)
        {
            stock[line.ProductId].Increase(line.Quantity);
            var lot = new StockLot(current.ShopId, to.Id, line.ProductId, line.Quantity, line.UnitCost, line.ExpiryDate, null, transfer.Id, now);
            db.StockLots.Add(lot);
            db.StockMovements.Add(new StockMovement(current.ShopId, to.Id, line.ProductId, StockMovementType.TransferIn, line.Quantity, line.UnitCost, transfer.Id, lot.Id, current.UserId, now));
        }

        // Optimistic concurrency (row version) prevents double receipt.
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(transfer);
    }

    public async Task<PagedResult<TransferDto>> TransfersAsync(string? status, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.StockView);
        var query = db.StockTransfers.AsNoTracking().Include(t => t.Lines).AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var s = EnumParse.Parse<StockTransferStatus>(status);
            query = query.Where(t => t.Status == s);
        }

        var paged = await query.OrderByDescending(t => t.SentAt).ToPagedAsync(page, pageSize, ct);
        return new PagedResult<TransferDto>(paged.Items.Select(ToDto).ToList(), paged.Total, paged.Page, paged.PageSize);
    }

    /// <summary>FEFO take with movements; returns weighted unit cost (shortage valued at average cost).</summary>
    private decimal TakeFromLots(Guid documentId, Guid warehouseId, Product product, IReadOnlyList<StockLot> lots, decimal qty, StockMovementType type, DateTimeOffset now)
    {
        var (allocations, shortage) = FefoAllocator.Allocate(lots.Where(l => l.ProductId == product.Id), qty);
        foreach (var a in allocations)
        {
            db.StockMovements.Add(new StockMovement(current.ShopId, warehouseId, product.Id, type, -a.Quantity, a.UnitCost, documentId, a.LotId, current.UserId, now));
        }

        if (shortage > 0)
        {
            db.StockMovements.Add(new StockMovement(current.ShopId, warehouseId, product.Id, type, -shortage, product.AverageCost, documentId, null, current.UserId, now));
        }

        var total = allocations.Sum(a => a.Quantity * a.UnitCost) + shortage * product.AverageCost;
        return Math.Round(total / qty, 4, MidpointRounding.AwayFromZero);
    }

    private void AddLot(Guid documentId, Guid warehouseId, Guid productId, decimal qty, decimal unitCost, StockMovementType type, DateTimeOffset now)
    {
        var lot = new StockLot(current.ShopId, warehouseId, productId, qty, unitCost, null, null, documentId, now);
        db.StockLots.Add(lot);
        db.StockMovements.Add(new StockMovement(current.ShopId, warehouseId, productId, type, qty, unitCost, documentId, lot.Id, current.UserId, now));
    }

    private async Task<Warehouse> ActiveWarehouseAsync(Guid id, CancellationToken ct)
    {
        var warehouse = await db.Warehouses.FirstOrDefaultAsync(w => w.Id == id && w.IsActive, ct) ?? throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
        current.RequireBranch(warehouse.BranchId);
        return warehouse;
    }

    private async Task<GoodsReceiptDto> ToDtoAsync(GoodsReceipt g, CancellationToken ct)
    {
        var supplierName = g.SupplierId is { } sid ? await db.Suppliers.Where(s => s.Id == sid).Select(s => s.Name).FirstOrDefaultAsync(ct) : null;
        var lineCount = g.Lines.Count > 0 ? g.Lines.Count : await db.GoodsReceipts.Where(x => x.Id == g.Id).Select(x => x.Lines.Count).FirstOrDefaultAsync(ct);
        return new GoodsReceiptDto(g.Id, g.Number, g.WarehouseId, g.SupplierId, supplierName, g.Total, g.PaidAmount, g.CreatedAt, lineCount);
    }

    private async Task<StockDocumentDto> ToDtoAsync(StockDocument d, CancellationToken ct)
    {
        var ids = d.Lines.Select(l => l.ProductId).Distinct().ToList();
        var names = await db.Products.Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return new StockDocumentDto(d.Id, d.Number, d.Kind.ToString(), d.WarehouseId, d.Reason, d.TotalCost, d.CreatedAt,
            d.Lines.Select(l => new StockDocumentLineDto(l.ProductId, names.GetValueOrDefault(l.ProductId), l.QuantityDelta, l.SystemQuantity, l.CountedQuantity, l.UnitCost)).ToList());
    }

    private static TransferDto ToDto(StockTransfer t) =>
        new(t.Id, t.Number, t.FromWarehouseId, t.ToWarehouseId, t.Status.ToString(), t.SentAt, t.ReceivedAt, t.Lines.Count);
}
