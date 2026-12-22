using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts.Platform;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Billing;

/// <summary>
/// Plans and manual invoicing. Online payment providers are out of scope: a platform admin marks invoices as paid.
/// Downgrades never delete data; limits are only enforced when adding new sellers/branches/products.
/// </summary>
public sealed class BillingService(IAppDbContext db, ICurrentUser current, IClock clock, IAuditWriter audit, IDocumentNumberService numbers)
{
    public const int MaxMonths = 12;

    public static IReadOnlyList<PlanDto> Plans() =>
        PlanCatalog.Plans.Values
            .Where(p => p.Code != PlanCode.Pilot)
            .OrderBy(p => p.MonthlyPrice)
            .Select(p => new PlanDto(p.Code.ToString(), p.MonthlyPrice, p.MaxSellers, p.MaxBranches, p.MaxProducts, p.Features.Select(f => f.ToString()).Order().ToList()))
            .ToList();

    public async Task<BillingDto> GetAsync(CancellationToken ct)
    {
        current.Require(Permission.BillingManage);
        var now = clock.UtcNow;
        var sub = await GetSubscriptionAsync(ct);
        var invoices = await db.Invoices.AsNoTracking().OrderByDescending(i => i.CreatedAt).Take(50).ToListAsync(ct);
        var sellers = await db.ShopMembers.CountAsync(m => m.IsActive && m.Role != ShopRole.Owner, ct);
        var branches = await db.Branches.CountAsync(b => b.IsActive, ct);
        var products = await db.Products.CountAsync(p => p.IsActive, ct);
        return new BillingDto(sub.Plan.ToString(), sub.EffectivePlan(now).ToString(), sub.Status.ToString(), sub.CurrentPeriodEnd, Plans(),
            invoices.Select(ToDto).ToList(), sellers, branches, products);
    }

    /// <summary>Requests a paid plan (creates a pending invoice) or switches to Free immediately.</summary>
    public async Task<BillingDto> RequestPlanAsync(RequestPlanRequest req, CancellationToken ct)
    {
        current.Require(Permission.BillingManage);
        var plan = EnumParse.Parse<PlanCode>(req.Plan);
        if (plan == PlanCode.Pilot || req.Months is < 1 or > MaxMonths)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        var now = clock.UtcNow;
        var sub = await GetSubscriptionAsync(ct);
        var pending = await db.Invoices.Where(i => i.Status == InvoiceStatus.Pending).ToListAsync(ct);
        foreach (var invoice in pending)
        {
            invoice.Cancel();
        }

        if (plan == PlanCode.Free)
        {
            sub.ChangePlan(PlanCode.Free, null);
            audit.Write(AuditActions.PlanChanged, nameof(Subscription), sub.Id, new { plan = plan.ToString() });
        }
        else
        {
            var shop = await db.GetShopAsync(current.ShopId, ct);
            var tz = BusinessClock.Resolve(shop.TimeZoneId);
            var today = BusinessClock.LocalDate(now, tz);
            var start = sub.Plan == plan && sub.CurrentPeriodEnd is { } end && end > now ? BusinessClock.LocalDate(end, tz) : today;
            var amount = PlanCatalog.Get(plan).MonthlyPrice * req.Months;
            var number = await numbers.NextAsync(current.ShopId, DocumentKinds.Invoice, ct);
            db.Invoices.Add(new Invoice(current.ShopId, number, plan, amount, start, start.AddMonths(req.Months).AddDays(-1), now));
        }

        await db.SaveChangesAsync(ct);
        return await GetAsync(ct);
    }

    public async Task CancelInvoiceAsync(Guid invoiceId, CancellationToken ct)
    {
        current.Require(Permission.BillingManage);
        var invoice = await db.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw DomainException.NotFound(ErrorCodes.InvoiceNotFound);
        invoice.Cancel();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Platform admin: list pending invoices across all shops.</summary>
    public async Task<IReadOnlyList<InvoiceDto>> PendingAsync(CancellationToken ct)
    {
        await RequirePlatformAdminAsync(ct);
        var list = await db.Invoices.IgnoreQueryFilters().AsNoTracking()
            .Where(i => i.Status == InvoiceStatus.Pending)
            .OrderBy(i => i.CreatedAt)
            .Take(200)
            .ToListAsync(ct);
        return list.Select(ToDto).ToList();
    }

    /// <summary>Platform admin confirms a manual payment: invoice → Paid, subscription switched/extended.</summary>
    public async Task<InvoiceDto> MarkPaidAsync(Guid invoiceId, MarkInvoicePaidRequest req, CancellationToken ct)
    {
        await RequirePlatformAdminAsync(ct);
        var now = clock.UtcNow;
        await using var tx = await db.BeginTransactionAsync(ct);
        var invoice = await db.Invoices.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == invoiceId, ct)
            ?? throw DomainException.NotFound(ErrorCodes.InvoiceNotFound);
        var shop = await db.Shops.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == invoice.ShopId, ct)
            ?? throw DomainException.NotFound(ErrorCodes.ShopNotFound);
        var sub = await db.Subscriptions.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.ShopId == invoice.ShopId, ct);
        if (sub is null)
        {
            sub = new Subscription(invoice.ShopId, invoice.Plan, now, null);
            db.Subscriptions.Add(sub);
        }

        invoice.MarkPaid(req.ExternalReference, now);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var (_, periodEndUtc) = BusinessClock.ToUtcRange(invoice.PeriodStart, invoice.PeriodEnd, tz);
        if (sub.Plan == invoice.Plan)
        {
            sub.ExtendTo(periodEndUtc);
        }
        else
        {
            sub.ChangePlan(invoice.Plan, periodEndUtc);
            audit.Write(AuditActions.PlanChanged, nameof(Subscription), sub.Id, new { plan = invoice.Plan.ToString() }, invoice.ShopId);
        }

        audit.Write(AuditActions.InvoicePaid, nameof(Invoice), invoice.Id, new { invoice.Number, invoice.Amount, req.ExternalReference }, invoice.ShopId);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDto(invoice);
    }

    /// <summary>Background job: subscriptions whose period ended become PastDue (effective plan falls back to Free).</summary>
    public async Task<int> ExpireAsync(CancellationToken ct)
    {
        var now = clock.UtcNow;
        var expired = await db.Subscriptions.IgnoreQueryFilters()
            .Where(s => s.Status == SubscriptionStatus.Active && s.CurrentPeriodEnd != null && s.CurrentPeriodEnd < now)
            .ToListAsync(ct);
        foreach (var sub in expired)
        {
            sub.MarkPastDue();
            audit.Write(AuditActions.PlanChanged, nameof(Subscription), sub.Id, new { status = "PastDue" }, sub.ShopId);
        }

        await db.SaveChangesAsync(ct);
        return expired.Count;
    }

    private async Task<Subscription> GetSubscriptionAsync(CancellationToken ct)
    {
        var sub = await db.Subscriptions.FirstOrDefaultAsync(ct);
        if (sub is null)
        {
            sub = new Subscription(current.ShopId, PlanCode.Pilot, clock.UtcNow, null);
            db.Subscriptions.Add(sub);
        }

        return sub;
    }

    private async Task RequirePlatformAdminAsync(CancellationToken ct)
    {
        if (!current.IsAuthenticated || !await db.Users.AnyAsync(u => u.Id == current.UserId && u.IsPlatformAdmin, ct))
        {
            throw DomainException.Forbidden();
        }
    }

    private static InvoiceDto ToDto(Invoice i) =>
        new(i.Id, i.Number, i.Plan.ToString(), i.Amount, i.PeriodStart, i.PeriodEnd, i.Status.ToString(), i.CreatedAt, i.PaidAt);
}
