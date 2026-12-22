using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts.Reports;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Reports;

/// <summary>
/// Read-only reports. Rules: amounts of reversed operations and the reversals themselves are excluded
/// ("effective" operations); delta-based sums (cash, debt) include both and net out naturally.
/// Gross profit is shown only when every sold line has a reliable cost.
/// </summary>
public sealed class ReportService(IAppDbContext db, ICurrentUser current, IClock clock, IFeatureGate features)
{
    public const int MaxRangeDays = 366;
    private static readonly OperationType[] IncomeTypes = [OperationType.Sale, OperationType.DebtRepayment];

    public async Task<DashboardDto> DashboardAsync(Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsToday);
        RequireBranchIfAny(branchId);
        var tz = await TimeZoneAsync(ct);
        var today = BusinessClock.LocalDate(clock.UtcNow, tz);
        var (from, to) = BusinessClock.ToUtcRange(today, today, tz);

        var sales = SalesIn(from, to, branchId);
        var salesTotal = await sales.SumAsync(s => s.Total, ct);
        var salesCount = await sales.CountAsync(ct);

        var all = OpsIn(from, to, branchId);
        var effective = Effective(all);
        var debtIssued = await all.Where(o => o.DebtDelta > 0 && o.Type != OperationType.Reversal).SumAsync(o => o.DebtDelta, ct);
        var repayments = await effective.Where(o => o.Type == OperationType.DebtRepayment).SumAsync(o => o.Amount, ct);
        var expenses = await effective.Where(o => o.Type == OperationType.Expense).SumAsync(o => o.Amount, ct);

        var cashAccounts = db.MoneyAccounts.Where(a => a.Kind == MoneyAccountKind.Cash).Select(a => a.Id);
        var cashToday = await all.Where(o => o.MoneyAccountId != null && cashAccounts.Contains(o.MoneyAccountId.Value)).SumAsync(o => o.CashDelta, ct);
        var nonCash = effective.Where(o => IncomeTypes.Contains(o.Type) && o.PaymentMethodId != null && o.MoneyAccountId != null && !cashAccounts.Contains(o.MoneyAccountId.Value));
        var nonCashGross = await nonCash.SumAsync(o => o.GrossAmount, ct);
        var nonCashNet = await nonCash.SumAsync(o => o.NetAmount, ct);
        var deductions = await effective.Where(o => IncomeTypes.Contains(o.Type)).SumAsync(o => o.DeductionAmount, ct);

        var customers = db.Customers.AsNoTracking().Where(c => !c.IsArchived);
        var receivables = await customers.Where(c => c.Balance > 0).SumAsync(c => c.Balance, ct);
        var advances = await customers.Where(c => c.Balance < 0).SumAsync(c => -c.Balance, ct);
        var debtors = await customers.CountAsync(c => c.Balance > 0, ct);

        var canStock = current.Has(Permission.StockView);
        var lowStock = canStock
            ? await (from s in db.StockLevels join p in db.Products on s.ProductId equals p.Id where p.IsActive && p.MinStock > 0 && s.Quantity <= p.MinStock select s.ProductId).CountAsync(ct)
            : 0;
        var expiryLimit = today.AddDays(30);
        var expiring = canStock ? await db.StockLots.CountAsync(l => l.Remaining > 0 && l.ExpiryDate != null && l.ExpiryDate <= expiryLimit, ct) : 0;
        var dead = await db.Notifications.CountAsync(n => n.Status == NotificationStatus.Dead, ct);

        return new DashboardDto(today, salesTotal, salesCount, debtIssued, repayments, receivables, advances, debtors, cashToday,
            nonCashGross, nonCashNet, deductions, expenses, lowStock, expiring, dead, await TopDebtorsAsync(5, ct));
    }

    public async Task<DebtAgingDto> DebtAgingAsync(CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var now = clock.UtcNow;
        var rows = await db.Customers.AsNoTracking().Where(c => !c.IsArchived && c.Balance > 0)
            .Select(c => new { c.Id, c.Name, c.Balance, c.DebtSince }).ToListAsync(ct);
        decimal b0 = 0, b8 = 0, b31 = 0, b90 = 0;
        foreach (var r in rows)
        {
            var days = r.DebtSince is { } since ? (int)(now - since).TotalDays : 0;
            switch (days)
            {
                case <= 7: b0 += r.Balance; break;
                case <= 30: b8 += r.Balance; break;
                case <= 90: b31 += r.Balance; break;
                default: b90 += r.Balance; break;
            }
        }

        var debtors = rows.OrderByDescending(r => r.Balance).Take(50)
            .Select(r => new TopDebtorDto(r.Id, r.Name, r.Balance, r.DebtSince is { } s ? (int)(now - s).TotalDays : null)).ToList();
        return new DebtAgingDto(rows.Sum(r => r.Balance), b0, b8, b31, b90, debtors);
    }

    public async Task<PnlDto> PnlAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        await features.EnsureFeatureAsync(PlanFeature.AdvancedReports, ct);
        RequireBranchIfAny(branchId);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);

        var sales = SalesIn(from, to, branchId);
        var revenue = await sales.SumAsync(s => s.Total, ct);
        var lines = sales.SelectMany(s => s.Lines);
        var lineCost = await lines.SumAsync(l => l.Quantity * l.UnitCost, ct);
        var unreliableRevenue = await lines.Where(l => !l.CostReliable).SumAsync(l => l.Total, ct);

        var returns = db.SaleReturns.AsNoTracking().Where(r => r.CreatedAt >= from && r.CreatedAt < to);
        if (branchId is { } bid)
        {
            returns = returns.Where(r => db.Sales.Any(s => s.Id == r.SaleId && s.BranchId == bid));
        }

        var returnsTotal = await returns.SumAsync(r => r.Total, ct);
        var returnsCost = await returns.SumAsync(r => r.CostTotal, ct);

        var effective = Effective(OpsIn(from, to, branchId));
        var deductions = await effective.Where(o => IncomeTypes.Contains(o.Type)).SumAsync(o => o.DeductionAmount, ct);
        var expenseRows = await (from o in effective.Where(o => o.Type == OperationType.Expense)
                                 group o by o.ExpenseCategoryId into g
                                 select new { CategoryId = g.Key, Amount = g.Sum(o => o.Amount) }).ToListAsync(ct);
        var categoryIds = expenseRows.Where(r => r.CategoryId != null).Select(r => r.CategoryId!.Value).ToList();
        var categoryNames = await db.ExpenseCategories.Where(c => categoryIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var expensesByCategory = expenseRows
            .Select(r => new ExpenseLineDto(r.CategoryId, r.CategoryId is { } id ? categoryNames.GetValueOrDefault(id, "?") : "-", r.Amount))
            .OrderByDescending(r => r.Amount).ToList();
        var expenses = expensesByCategory.Sum(e => e.Amount);

        var lossTypes = new[] { StockMovementType.WriteOff, StockMovementType.InventoryAdjustment };
        var movements = db.StockMovements.AsNoTracking().Where(m => m.CreatedAt >= from && m.CreatedAt < to && lossTypes.Contains(m.Type));
        if (branchId is { } b)
        {
            movements = movements.Where(m => db.Warehouses.Any(w => w.Id == m.WarehouseId && w.BranchId == b));
        }

        // Losses positive; positive count adjustments reduce losses.
        var writeOffs = Money.Round(-await movements.SumAsync(m => m.QuantityDelta * m.UnitCost, ct));

        var reliable = unreliableRevenue == 0;
        var netRevenue = revenue - returnsTotal;
        decimal? cogs = reliable ? Money.Round(lineCost - returnsCost) : null;
        decimal? gross = cogs is { } c ? netRevenue - c : null;
        decimal? net = gross is { } g2 ? gross - deductions - expenses - writeOffs : null;
        const string formula = "NetRevenue = Revenue − Returns; GrossProfit = NetRevenue − COGS (FEFO lot cost); NetProfit = GrossProfit − Deductions − Expenses − WriteOffs";
        return new PnlDto(fromDate, toDate, revenue, returnsTotal, netRevenue, cogs, gross, reliable, unreliableRevenue, deductions, expenses, expensesByCategory, writeOffs, net, formula);
    }

    public async Task<IReadOnlyList<AbcItemDto>> AbcAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        await features.EnsureFeatureAsync(PlanFeature.AdvancedReports, ct);
        RequireBranchIfAny(branchId);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var rows = await SalesIn(from, to, branchId).SelectMany(s => s.Lines)
            .GroupBy(l => new { l.ProductId, l.ProductName })
            .Select(g => new { g.Key.ProductId, g.Key.ProductName, Revenue = g.Sum(l => l.Total), Quantity = g.Sum(l => l.Quantity - l.ReturnedQuantity) })
            .OrderByDescending(x => x.Revenue).ToListAsync(ct);
        var total = rows.Sum(r => r.Revenue);
        var result = new List<AbcItemDto>(rows.Count);
        decimal cumulative = 0;
        foreach (var r in rows)
        {
            var share = total == 0 ? 0 : Math.Round(r.Revenue / total, 4);
            var cls = cumulative < 0.80m ? "A" : cumulative < 0.95m ? "B" : "C";
            cumulative += share;
            result.Add(new AbcItemDto(r.ProductId, r.ProductName, r.Revenue, r.Quantity, share, Math.Min(1m, cumulative), cls));
        }

        return result;
    }

    public async Task<IReadOnlyList<HourlyDto>> HourlyAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        RequireBranchIfAny(branchId);
        var tz = await TimeZoneAsync(ct);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var rows = await SalesIn(from, to, branchId).Select(s => new { s.CreatedAt, s.Total }).ToListAsync(ct);
        var byHour = rows.GroupBy(r => TimeZoneInfo.ConvertTime(r.CreatedAt, tz).Hour).ToDictionary(g => g.Key, g => (Total: g.Sum(x => x.Total), Count: g.Count()));
        return Enumerable.Range(0, 24).Select(h => byHour.TryGetValue(h, out var v) ? new HourlyDto(h, v.Total, v.Count) : new HourlyDto(h, 0, 0)).ToList();
    }

    public async Task<IReadOnlyList<DailyPointDto>> DailyAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        RequireBranchIfAny(branchId);
        var tz = await TimeZoneAsync(ct);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var sales = await SalesIn(from, to, branchId).Select(s => new { s.CreatedAt, s.Total }).ToListAsync(ct);
        var ops = await Effective(OpsIn(from, to, branchId))
            .Where(o => o.Type == OperationType.DebtRepayment || o.Type == OperationType.Expense || o.Type == OperationType.DebtIssue)
            .Select(o => new { o.CreatedAt, o.Type, o.Amount }).ToListAsync(ct);
        DateOnly Local(DateTimeOffset utc) => BusinessClock.LocalDate(utc, tz);
        var result = new List<DailyPointDto>();
        for (var d = fromDate; d <= toDate; d = d.AddDays(1))
        {
            var day = d;
            var dayOps = ops.Where(o => Local(o.CreatedAt) == day).ToList();
            result.Add(new DailyPointDto(day,
                sales.Where(s => Local(s.CreatedAt) == day).Sum(s => s.Total),
                dayOps.Where(o => o.Type == OperationType.DebtRepayment).Sum(o => o.Amount),
                dayOps.Where(o => o.Type == OperationType.DebtIssue).Sum(o => o.Amount),
                dayOps.Where(o => o.Type == OperationType.Expense).Sum(o => o.Amount)));
        }

        return result;
    }

    public async Task<IReadOnlyList<StaffKpiDto>> StaffAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        await features.EnsureFeatureAsync(PlanFeature.AdvancedReports, ct);
        RequireBranchIfAny(branchId);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var sales = await SalesIn(from, to, branchId).GroupBy(s => s.CreatedBy)
            .Select(g => new { UserId = g.Key, Count = g.Count(), Total = g.Sum(s => s.Total), Discounts = g.Sum(s => s.DiscountTotal) })
            .ToDictionaryAsync(x => x.UserId, ct);
        var returns = await db.SaleReturns.Where(r => r.CreatedAt >= from && r.CreatedAt < to).GroupBy(r => r.CreatedBy)
            .Select(g => new { UserId = g.Key, Total = g.Sum(r => r.Total) }).ToDictionaryAsync(x => x.UserId, x => x.Total, ct);
        var reversals = await OpsIn(from, to, branchId).Where(o => o.Type == OperationType.Reversal).GroupBy(o => o.CreatedBy)
            .Select(g => new { UserId = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.UserId, x => x.Count, ct);
        var shifts = db.CashShifts.Where(s => s.ClosedAt >= from && s.ClosedAt < to && s.Discrepancy != null);
        if (branchId is { } bid)
        {
            shifts = shifts.Where(s => s.BranchId == bid);
        }

        var discrepancies = await shifts.GroupBy(s => s.UserId).Select(g => new { UserId = g.Key, Sum = g.Sum(s => s.Discrepancy!.Value) })
            .ToDictionaryAsync(x => x.UserId, x => x.Sum, ct);
        var memberIds = await db.ShopMembers.Select(m => m.UserId).ToListAsync(ct);
        var userIds = memberIds.Concat(sales.Keys).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        return userIds.Select(id =>
            {
                var s = sales.GetValueOrDefault(id);
                var count = s?.Count ?? 0;
                var total = s?.Total ?? 0;
                return new StaffKpiDto(id, names.GetValueOrDefault(id, "?"), count, total, count == 0 ? 0 : Money.Round(total / count),
                    returns.GetValueOrDefault(id), s?.Discounts ?? 0, reversals.GetValueOrDefault(id), discrepancies.GetValueOrDefault(id));
            })
            .OrderByDescending(k => k.SalesTotal).ToList();
    }

    public async Task<IReadOnlyList<CashAccountReportDto>> AccountsAsync(DateOnly fromDate, DateOnly toDate, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var accounts = await db.MoneyAccounts.AsNoTracking().OrderBy(a => a.Name).ToListAsync(ct);
        if (current.BranchIds.Count > 0)
        {
            accounts = accounts.Where(a => current.BranchIds.Contains(a.BranchId)).ToList();
        }

        var withAccount = db.Operations.AsNoTracking().Where(o => o.MoneyAccountId != null);
        var opening = await withAccount.Where(o => o.CreatedAt < from).GroupBy(o => o.MoneyAccountId!.Value)
            .Select(g => new { Id = g.Key, Sum = g.Sum(o => o.CashDelta) }).ToDictionaryAsync(x => x.Id, x => x.Sum, ct);
        var period = await withAccount.Where(o => o.CreatedAt >= from && o.CreatedAt < to).GroupBy(o => o.MoneyAccountId!.Value)
            .Select(g => new { Id = g.Key, In = g.Where(o => o.CashDelta > 0).Sum(o => o.CashDelta), Out = g.Where(o => o.CashDelta < 0).Sum(o => -o.CashDelta) })
            .ToDictionaryAsync(x => x.Id, ct);
        return accounts.Select(a =>
        {
            var open = opening.GetValueOrDefault(a.Id);
            var p = period.GetValueOrDefault(a.Id);
            var inflow = p?.In ?? 0;
            var outflow = p?.Out ?? 0;
            return new CashAccountReportDto(a.Id, a.Name, a.Kind.ToString(), open, inflow, outflow, open + inflow - outflow);
        }).ToList();
    }

    public async Task<IReadOnlyList<PaymentMethodReportDto>> PaymentMethodsAsync(DateOnly fromDate, DateOnly toDate, Guid? branchId, CancellationToken ct)
    {
        current.Require(Permission.ReportsFull);
        RequireBranchIfAny(branchId);
        var (from, to) = await RangeAsync(fromDate, toDate, ct);
        var rows = await Effective(OpsIn(from, to, branchId)).Where(o => IncomeTypes.Contains(o.Type) && o.PaymentMethodId != null)
            .GroupBy(o => o.PaymentMethodId)
            .Select(g => new { Id = g.Key, Gross = g.Sum(o => o.GrossAmount), Deduction = g.Sum(o => o.DeductionAmount), Net = g.Sum(o => o.NetAmount), Count = g.Count() })
            .ToListAsync(ct);
        var names = await db.PaymentMethods.ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        return rows.Select(r => new PaymentMethodReportDto(r.Id, r.Id is { } id ? names.GetValueOrDefault(id, "?") : "-", r.Gross, r.Deduction, r.Net, r.Count))
            .OrderByDescending(r => r.Gross).ToList();
    }

    private async Task<List<TopDebtorDto>> TopDebtorsAsync(int take, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var rows = await db.Customers.AsNoTracking().Where(c => !c.IsArchived && c.Balance > 0).OrderByDescending(c => c.Balance).Take(take)
            .Select(c => new { c.Id, c.Name, c.Balance, c.DebtSince }).ToListAsync(ct);
        return rows.Select(r => new TopDebtorDto(r.Id, r.Name, r.Balance, r.DebtSince is { } s ? (int)(now - s).TotalDays : null)).ToList();
    }

    private IQueryable<Domain.Sales.Sale> SalesIn(DateTimeOffset from, DateTimeOffset to, Guid? branchId)
    {
        var q = db.Sales.AsNoTracking().Where(s => s.CreatedAt >= from && s.CreatedAt < to);
        if (branchId is { } b)
        {
            q = q.Where(s => s.BranchId == b);
        }
        else if (current.BranchIds.Count > 0)
        {
            var allowed = current.BranchIds;
            q = q.Where(s => allowed.Contains(s.BranchId));
        }

        return q;
    }

    private IQueryable<Operation> OpsIn(DateTimeOffset from, DateTimeOffset to, Guid? branchId)
    {
        var q = db.Operations.AsNoTracking().Where(o => o.CreatedAt >= from && o.CreatedAt < to);
        if (branchId is { } b)
        {
            q = q.Where(o => o.BranchId == b);
        }
        else if (current.BranchIds.Count > 0)
        {
            var allowed = current.BranchIds;
            q = q.Where(o => o.BranchId == null || allowed.Contains(o.BranchId.Value));
        }

        return q;
    }

    private IQueryable<Operation> Effective(IQueryable<Operation> q) =>
        q.Where(o => o.Type != OperationType.Reversal && !db.Operations.Any(r => r.ReversedOperationId == o.Id));

    private void RequireBranchIfAny(Guid? branchId)
    {
        if (branchId is { } b)
        {
            current.RequireBranch(b);
        }
    }

    private async Task<TimeZoneInfo> TimeZoneAsync(CancellationToken ct) =>
        BusinessClock.Resolve((await db.GetShopAsync(current.ShopId, ct)).TimeZoneId);

    private async Task<(DateTimeOffset From, DateTimeOffset To)> RangeAsync(DateOnly from, DateOnly to, CancellationToken ct)
    {
        if (to < from || to.DayNumber - from.DayNumber >= MaxRangeDays)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        return BusinessClock.ToUtcRange(from, to, await TimeZoneAsync(ct));
    }
}

/// <summary>Nightly check: cached customer/supplier balances must equal the sum of journal deltas. Mismatches are audited, never auto-fixed.</summary>
public sealed class ReconciliationService(IAppDbContext db, IClock clock, IAuditWriter audit)
{
    public async Task<ReconciliationResultDto> RunAsync(CancellationToken ct)
    {
        var customerSums = await db.Operations.AsNoTracking().Where(o => o.CustomerId != null).GroupBy(o => o.CustomerId!.Value)
            .Select(g => new { Id = g.Key, Sum = g.Sum(o => o.DebtDelta) }).ToDictionaryAsync(x => x.Id, x => x.Sum, ct);
        var customers = await db.Customers.AsNoTracking().Select(c => new { c.Id, c.ShopId, c.Balance }).ToListAsync(ct);
        var mismatches = 0;
        foreach (var c in customers)
        {
            var expected = customerSums.GetValueOrDefault(c.Id);
            if (expected != c.Balance)
            {
                mismatches++;
                audit.Write(AuditActions.ReconciliationMismatch, "Customer", c.Id, new { Cached = c.Balance, Journal = expected }, c.ShopId);
            }
        }

        var supplierSums = await db.Operations.AsNoTracking().Where(o => o.SupplierId != null).GroupBy(o => o.SupplierId!.Value)
            .Select(g => new { Id = g.Key, Sum = g.Sum(o => o.SupplierDebtDelta) }).ToDictionaryAsync(x => x.Id, x => x.Sum, ct);
        var suppliers = await db.Suppliers.AsNoTracking().Select(s => new { s.Id, s.ShopId, s.Balance }).ToListAsync(ct);
        var supplierMismatches = 0;
        foreach (var s in suppliers)
        {
            var expected = supplierSums.GetValueOrDefault(s.Id);
            if (expected != s.Balance)
            {
                supplierMismatches++;
                audit.Write(AuditActions.ReconciliationMismatch, "Supplier", s.Id, new { Cached = s.Balance, Journal = expected }, s.ShopId);
            }
        }

        if (mismatches + supplierMismatches > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return new ReconciliationResultDto(customers.Count, mismatches, suppliers.Count, supplierMismatches, clock.UtcNow);
    }
}
