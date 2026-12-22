using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Ledger;
using HisobNavo.Application.Notifications;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Sales;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Sales;

public sealed record SaleFilter(DateOnly? From, DateOnly? To, Guid? CustomerId, Guid? CreatedBy, Guid? ShiftId, string? Search, int Page = 1, int PageSize = 50);

/// <summary>POS: sales with FEFO stock write-off, mixed payments (incl. credit), returns and non-fiscal receipts.</summary>
public sealed class SalesService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    ILockService locks,
    IDocumentNumberService numbers,
    OperationContextFactory contexts,
    NotificationComposer notifications)
{
    public async Task<(SaleDto Sale, bool Created)> CreateAsync(CreateSaleRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.SalesCreate);
        AccessExtensions.RequireKey(idempotencyKey);
        var replay = await db.Sales.AsNoTracking().Where(s => s.IdempotencyKey == idempotencyKey).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (replay is { } existingId)
        {
            return (await GetAsync(existingId, ct), false);
        }

        if (req.Lines is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.SaleEmpty);
        }

        if (req.Payments is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.PaymentsMismatch);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        var branch = await db.GetBranchOrMainAsync(req.BranchId, ct);
        current.RequireBranch(branch.Id);
        var warehouse = await db.GetWarehouseAsync(req.WarehouseId, branch.Id, ct);
        if (warehouse.BranchId != branch.Id)
        {
            throw DomainException.NotFound(ErrorCodes.WarehouseNotFound);
        }

        var shift = await contexts.OpenShiftAsync(ct);
        if (shift is null && shop.RequireShiftForSales)
        {
            throw DomainException.Conflict(ErrorCodes.ShiftRequired);
        }

        var productIds = req.Lines.Select(l => l.ProductId).Distinct().ToList();
        var products = await db.Products.Where(p => productIds.Contains(p.Id) && p.IsActive).ToDictionaryAsync(p => p.Id, ct);
        if (products.Count != productIds.Count)
        {
            throw DomainException.NotFound(ErrorCodes.ProductNotFound);
        }

        var hasDiscount = req.ReceiptDiscount != 0 || req.Lines.Any(l => l.Discount != 0 || (l.UnitPrice is { } price && price != products[l.ProductId].SalePrice));
        if (hasDiscount && !current.Has(Permission.SalesDiscount))
        {
            throw DomainException.Forbidden(ErrorCodes.DiscountNotAllowed);
        }

        var allowNegative = shop.AllowNegativeStock || (req.ConfirmNegativeStock && current.Has(Permission.StockNegativeOverride));

        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.Sale, ct);
            Customer? customer = null;
            if (req.CustomerId is { } customerId)
            {
                customer = await locks.CustomerForUpdateAsync(current.ShopId, customerId, ct) ?? throw DomainException.NotFound(ErrorCodes.CustomerNotFound);
                DebtPolicy.EnsureActive(customer);
            }

            var now = clock.UtcNow;
            var sale = new Sale(current.ShopId, branch.Id, warehouse.Id, number, customer?.Id, shift?.Id, current.UserId, now, idempotencyKey);
            sale.SetComment(req.Comment);

            var stock = await locks.StockForUpdateAsync(current.ShopId, warehouse.Id, productIds, ct);
            var lots = await locks.LotsForUpdateAsync(current.ShopId, warehouse.Id, productIds, ct);
            foreach (var line in req.Lines)
            {
                var product = products[line.ProductId];
                Quantity.EnsurePositive(line.Quantity);
                stock[product.Id].Decrease(line.Quantity, allowNegative);

                var (allocations, shortage) = FefoAllocator.Allocate(lots.Where(l => l.ProductId == product.Id), line.Quantity);
                var totalCost = allocations.Sum(a => a.Quantity * a.UnitCost) + shortage * product.AverageCost;
                var unitCost = Math.Round(totalCost / line.Quantity, 4, MidpointRounding.AwayFromZero);
                var reliable = product.CostReliable && (shortage == 0 || product.AverageCost > 0);
                foreach (var a in allocations)
                {
                    db.StockMovements.Add(new StockMovement(current.ShopId, warehouse.Id, product.Id, StockMovementType.Sale, -a.Quantity, a.UnitCost, sale.Id, a.LotId, current.UserId, now));
                }

                if (shortage > 0)
                {
                    db.StockMovements.Add(new StockMovement(current.ShopId, warehouse.Id, product.Id, StockMovementType.Sale, -shortage, product.AverageCost, sale.Id, null, current.UserId, now));
                }

                sale.AddLine(product.Id, product.Name, line.Quantity, line.UnitPrice ?? product.SalePrice, line.Discount, unitCost, reliable);
            }

            sale.ApplyReceiptDiscount(req.ReceiptDiscount, req.DiscountReason);

            var creditTotal = req.Payments.Where(p => p.IsCredit).Sum(p => p.Amount);
            if (creditTotal > 0)
            {
                if (customer is null)
                {
                    throw new DomainException(ErrorCodes.CustomerRequired);
                }

                var overLimit = DebtPolicy.CheckLimit(customer, creditTotal, shop.DefaultDebtLimit, req.ConfirmLimit);
                if (overLimit)
                {
                    audit.Write(AuditActions.LimitOverride, nameof(Sale), sale.Id, new { customer.Balance, Amount = creditTotal, Limit = customer.EffectiveLimit(shop.DefaultDebtLimit) });
                }
            }

            var baseCtx = await contexts.CreateAsync(idempotencyKey, branch.Id, req.Comment, ct);
            var ops = new List<Operation>();
            for (var i = 0; i < req.Payments.Count; i++)
            {
                var payment = req.Payments[i];
                Money.EnsureValid(payment.Amount);
                var ctx = i == 0 ? baseCtx : baseCtx with { IdempotencyKey = Operation.DeriveKey(idempotencyKey, i) };
                if (payment.IsCredit)
                {
                    sale.AddPayment(new SalePayment(sale.Id, null, true, payment.Amount, 0m, payment.Amount));
                    var op = Operation.SalePayment(ctx, sale.Id, customer!.Id, null, null, DeductionResult.None(payment.Amount));
                    customer.ApplyDebtDelta(op.DebtDelta, now);
                    ops.Add(op);
                }
                else
                {
                    var method = await contexts.ActiveMethodAsync(payment.PaymentMethodId, ct);
                    var deduction = await contexts.DeductionAsync(method, payment.Amount, null, shop.TimeZoneId, ct);
                    sale.AddPayment(new SalePayment(sale.Id, method.Id, false, payment.Amount, deduction.Deduction, deduction.Net));
                    ops.Add(Operation.SalePayment(ctx, sale.Id, customer?.Id, method.MoneyAccountId, method.Id, deduction));
                }
            }

            sale.EnsurePaymentsMatch();
            db.Sales.Add(sale);
            db.Operations.AddRange(ops);
            audit.Write(AuditActions.SaleCreated, nameof(Sale), sale.Id, new { sale.Number, sale.Total, Lines = sale.Lines.Count });
            if (sale.DiscountTotal > 0)
            {
                audit.Write(AuditActions.SaleDiscount, nameof(Sale), sale.Id, new { sale.DiscountTotal, sale.DiscountReason });
            }

            if (customer is not null)
            {
                foreach (var op in ops.Where(o => o.DebtDelta != 0))
                {
                    await notifications.EnqueueForOperationAsync(shop, customer, op, ct);
                }
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (await GetAsync(sale.Id, ct), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var id = await db.Sales.AsNoTracking().Where(s => s.IdempotencyKey == idempotencyKey).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct)
                ?? throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
            return (await GetAsync(id, ct), false);
        }
    }

    public async Task<PagedResult<SaleListItem>> ListAsync(SaleFilter filter, CancellationToken ct)
    {
        current.Require(Permission.SalesCreate);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var query = db.Sales.AsNoTracking();
        if (!current.Has(Permission.ReportsFull))
        {
            query = query.Where(s => s.CreatedBy == current.UserId);
        }

        if (filter.From is not null || filter.To is not null)
        {
            var today = BusinessClock.LocalDate(clock.UtcNow, tz);
            var (fromUtc, toUtc) = BusinessClock.ToUtcRange(filter.From ?? new DateOnly(2000, 1, 1), filter.To ?? today, tz);
            query = query.Where(s => s.CreatedAt >= fromUtc && s.CreatedAt < toUtc);
        }

        if (filter.CustomerId is { } cid)
        {
            query = query.Where(s => s.CustomerId == cid);
        }

        if (filter.CreatedBy is { } uid)
        {
            query = query.Where(s => s.CreatedBy == uid);
        }

        if (filter.ShiftId is { } shiftId)
        {
            query = query.Where(s => s.CashShiftId == shiftId);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim().ToUpperInvariant();
            query = query.Where(s => s.Number.Contains(term));
        }

        var projected = from s in query
                        join c in db.Customers on s.CustomerId equals c.Id into cs
                        from c in cs.DefaultIfEmpty()
                        join u in db.Users on s.CreatedBy equals u.Id into us
                        from u in us.DefaultIfEmpty()
                        orderby s.CreatedAt descending
                        select new SaleListItem(s.Id, s.Number, c != null ? c.Name : null, s.Total, s.ReturnedTotal, s.Status.ToString(), u != null ? u.FullName : null, s.CreatedAt);
        return await projected.ToPagedAsync(filter.Page, filter.PageSize, ct);
    }

    public async Task<SaleDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SalesCreate);
        var sale = await LoadAsync(id, ct);
        var customerName = sale.CustomerId is { } cid ? await db.Customers.Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(ct) : null;
        var userName = await db.Users.Where(u => u.Id == sale.CreatedBy).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var payments = await PaymentsAsync(sale, ct);
        return new SaleDto(
            sale.Id, sale.Number, sale.BranchId, sale.CustomerId, customerName, sale.Status.ToString(), sale.Subtotal, sale.DiscountTotal, sale.DiscountReason,
            sale.Total, sale.ReturnedTotal, current.Has(Permission.ReportsFull) && sale.CostReliable ? sale.GrossProfit : null, sale.Comment,
            sale.CreatedBy, userName, sale.CreatedAt, Lines(sale), payments);
    }

    /// <summary>Non-fiscal receipt (V2): printable data, no fiscal registration.</summary>
    public async Task<ReceiptDto> ReceiptAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SalesCreate);
        var sale = await LoadAsync(id, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var branch = await db.Branches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == sale.BranchId, ct);
        var seller = await db.Users.Where(u => u.Id == sale.CreatedBy).Select(u => u.FullName).FirstOrDefaultAsync(ct);
        var customer = sale.CustomerId is { } cid ? await db.Customers.Where(c => c.Id == cid).Select(c => c.Name).FirstOrDefaultAsync(ct) : null;
        return new ReceiptDto(shop.Name, branch?.Address ?? shop.Address, sale.Number, sale.CreatedAt, seller, customer, Lines(sale),
            sale.Subtotal, sale.DiscountTotal, sale.Total, await PaymentsAsync(sale, ct), NonFiscal: true);
    }

    public async Task<(SaleReturnDto Return, bool Created)> ReturnAsync(Guid saleId, CreateReturnRequest req, Guid idempotencyKey, CancellationToken ct)
    {
        current.Require(Permission.SalesReturn);
        AccessExtensions.RequireKey(idempotencyKey);
        var existing = await db.SaleReturns.AsNoTracking().FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return existing.SaleId == saleId ? (ToDto(existing), false) : throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
        }

        if (req.Lines is not { Count: > 0 })
        {
            throw new DomainException(ErrorCodes.SaleEmpty);
        }

        var shop = await db.GetShopAsync(current.ShopId, ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        try
        {
            await locks.LockSaleAsync(current.ShopId, saleId, ct);
            var sale = await db.Sales.Include(s => s.Lines).Include(s => s.Payments).FirstOrDefaultAsync(s => s.Id == saleId, ct)
                ?? throw DomainException.NotFound(ErrorCodes.SaleNotFound);
            current.RequireBranch(sale.BranchId);

            Customer? customer = null;
            if (sale.CustomerId is { } cid)
            {
                customer = await locks.CustomerForUpdateAsync(current.ShopId, cid, ct);
            }

            if (req.ToCustomerDebt && customer is null)
            {
                throw new DomainException(ErrorCodes.CustomerRequired);
            }

            PaymentMethod? method = null;
            if (!req.ToCustomerDebt)
            {
                method = await contexts.ActiveMethodAsync(req.RefundPaymentMethodId, ct);
            }

            var shift = await contexts.OpenShiftAsync(ct);
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.SaleReturn, ct);
            var now = clock.UtcNow;
            var ret = new SaleReturn(current.ShopId, sale.Id, number, method?.Id, req.ToCustomerDebt, req.Reason, shift?.Id, current.UserId, now, idempotencyKey);

            var restockIds = new List<Guid>();
            foreach (var line in req.Lines)
            {
                var saleLine = sale.Lines.FirstOrDefault(l => l.Id == line.SaleLineId) ?? throw DomainException.NotFound(ErrorCodes.SaleNotFound);
                ret.AddLine(saleLine, line.Quantity, line.Restock);
                if (line.Restock)
                {
                    restockIds.Add(saleLine.ProductId);
                }
            }

            if (restockIds.Count > 0)
            {
                var stock = await locks.StockForUpdateAsync(current.ShopId, sale.WarehouseId, restockIds.Distinct(), ct);
                foreach (var line in ret.Lines.Where(l => l.Restock))
                {
                    stock[line.ProductId].Increase(line.Quantity);
                    var lot = new StockLot(current.ShopId, sale.WarehouseId, line.ProductId, line.Quantity, line.UnitCost, null, null, ret.Id, now);
                    db.StockLots.Add(lot);
                    db.StockMovements.Add(new StockMovement(current.ShopId, sale.WarehouseId, line.ProductId, StockMovementType.SaleReturn, line.Quantity, line.UnitCost, ret.Id, lot.Id, current.UserId, now));
                }
            }

            sale.RegisterReturn(ret.Total);
            var ctx = await contexts.CreateAsync(idempotencyKey, sale.BranchId, req.Reason, ct);
            var op = Operation.SaleRefund(ctx, sale.Id, ret.Id, customer?.Id, method?.MoneyAccountId, method?.Id, ret.Total);
            customer?.ApplyDebtDelta(op.DebtDelta, now);

            db.SaleReturns.Add(ret);
            db.Operations.Add(op);
            audit.Write(AuditActions.SaleReturned, nameof(Sale), sale.Id, new { ReturnId = ret.Id, ret.Number, ret.Total, req.Reason });
            if (customer is not null && op.DebtDelta != 0)
            {
                await notifications.EnqueueForOperationAsync(shop, customer, op, ct);
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (ToDto(ret), true);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            await tx.RollbackAsync(ct);
            db.ClearTracking();
            var replay = await db.SaleReturns.AsNoTracking().FirstOrDefaultAsync(r => r.IdempotencyKey == idempotencyKey, ct);
            return replay is not null && replay.SaleId == saleId ? (ToDto(replay), false) : throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
        }
    }

    public async Task<IReadOnlyList<SaleReturnDto>> ReturnsAsync(Guid saleId, CancellationToken ct)
    {
        current.Require(Permission.SalesCreate);
        var returns = await db.SaleReturns.AsNoTracking().Where(r => r.SaleId == saleId).OrderBy(r => r.CreatedAt).ToListAsync(ct);
        return returns.Select(ToDto).ToList();
    }

    private async Task<Sale> LoadAsync(Guid id, CancellationToken ct)
    {
        var sale = await db.Sales.AsNoTracking().Include(s => s.Lines).Include(s => s.Payments).FirstOrDefaultAsync(s => s.Id == id, ct)
            ?? throw DomainException.NotFound(ErrorCodes.SaleNotFound);
        if (!current.Has(Permission.ReportsFull) && sale.CreatedBy != current.UserId && !current.Has(Permission.SalesReturn))
        {
            throw DomainException.NotFound(ErrorCodes.SaleNotFound);
        }

        return sale;
    }

    private static List<SaleLineDto> Lines(Sale sale) =>
        sale.Lines.Select(l => new SaleLineDto(l.Id, l.ProductId, l.ProductName, l.Quantity, l.UnitPrice, l.Discount, l.Total, l.ReturnedQuantity)).ToList();

    private async Task<List<SalePaymentDto>> PaymentsAsync(Sale sale, CancellationToken ct)
    {
        var methodIds = sale.Payments.Where(p => p.PaymentMethodId != null).Select(p => p.PaymentMethodId!.Value).ToList();
        var names = await db.PaymentMethods.Where(p => methodIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, ct);
        return sale.Payments.Select(p => new SalePaymentDto(p.PaymentMethodId, p.PaymentMethodId is { } m ? names.GetValueOrDefault(m) : null, p.IsCredit, p.Amount, p.Deduction, p.Net)).ToList();
    }

    private static SaleReturnDto ToDto(SaleReturn r) => new(r.Id, r.Number, r.SaleId, r.Total, r.Reason, r.CreatedAt);
}
