using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Ledger;

public sealed record CustomerStatementDto(CustomerDto Customer, decimal OpeningBalance, decimal ClosingBalance, IReadOnlyList<OperationDto> Operations);

public sealed class CustomerService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    OperationContextFactory contexts)
{
    public async Task<PagedResult<CustomerListItem>> ListAsync(string? search, string? filter, string? sort, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var query = db.Customers.AsNoTracking();
        query = (filter ?? "all").ToLowerInvariant() switch
        {
            "debtors" => query.Where(c => !c.IsArchived && c.Balance > 0),
            "advances" => query.Where(c => !c.IsArchived && c.Balance < 0),
            "archived" => query.Where(c => c.IsArchived),
            _ => query.Where(c => !c.IsArchived),
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim().ToLower();
            var digits = new string(term.Where(char.IsDigit).ToArray());
            query = digits.Length >= 3
                ? query.Where(c => c.Name.ToLower().Contains(term) || (c.Phone != null && c.Phone.Contains(digits)))
                : query.Where(c => c.Name.ToLower().Contains(term));
        }

        query = (sort ?? "balance").ToLowerInvariant() switch
        {
            "name" => query.OrderBy(c => c.Name),
            "recent" => query.OrderByDescending(c => c.LastOperationAt),
            "oldest_debt" => query.OrderBy(c => c.DebtSince == null).ThenBy(c => c.DebtSince),
            _ => query.OrderByDescending(c => c.Balance).ThenBy(c => c.Name),
        };

        var paged = await query.ToPagedAsync(page, pageSize, ct);
        var linked = await LinkedSetAsync(paged.Items.Select(c => c.Id).ToList(), ct);
        var now = clock.UtcNow;
        var items = paged.Items.Select(c => new CustomerListItem(
            c.Id, c.Name, c.Phone, c.Balance, c.DebtLimit, c.LastOperationAt,
            c.DebtSince is { } since ? (int)(now - since).TotalDays : null,
            linked.Contains(c.Id), c.IsArchived)).ToList();
        return new PagedResult<CustomerListItem>(items, paged.Total, paged.Page, paged.PageSize);
    }

    public async Task<CustomerDto> GetAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var customer = await FindAsync(id, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        return await ToDtoAsync(customer, shop, ct);
    }

    /// <summary>Creates a customer; an opening balance is recorded as a journal entry (idempotent by key).</summary>
    public Task<(CustomerDto Customer, bool Created)> CreateAsync(SaveCustomerRequest req, Guid idempotencyKey, CancellationToken ct) =>
        CreateCoreAsync(req, idempotencyKey, retryOnRace: true, ct);

    private async Task<(CustomerDto Customer, bool Created)> CreateCoreAsync(SaveCustomerRequest req, Guid idempotencyKey, bool retryOnRace, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        AccessExtensions.RequireKey(idempotencyKey);
        var shop = await db.GetShopAsync(current.ShopId, ct);

        // Replay: the same key always yields the same customer (tenant query filter scopes the lookup).
        var existing = await db.Customers.FirstOrDefaultAsync(c => c.CreationKey == idempotencyKey, ct);
        if (existing is not null)
        {
            return (await ToDtoAsync(existing, shop, ct), false);
        }

        if (await db.Operations.AsNoTracking().AnyAsync(o => o.IdempotencyKey == idempotencyKey, ct))
        {
            throw DomainException.Conflict(ErrorCodes.IdempotencyKeyReused);
        }

        var customer = new Customer(current.ShopId, req.Name, req.Phone, req.DebtLimit, clock.UtcNow, idempotencyKey);
        customer.Update(req.Name, req.Phone, req.DebtLimit, req.Note);
        customer.SetNotificationPreferences(req.NotificationsConsent, req.Language ?? shop.Language);
        await EnsurePhoneUniqueAsync(customer.Phone, null, ct);
        db.Customers.Add(customer);

        if (req.OpeningBalance is { } opening && opening != 0)
        {
            if (opening < 0)
            {
                throw new DomainException(ErrorCodes.AmountInvalid);
            }

            var ctx = await contexts.CreateAsync(idempotencyKey, null, null, ct);
            var op = Operation.OpeningBalance(ctx, customer.Id, opening);
            customer.ApplyDebtDelta(op.DebtDelta, op.CreatedAt);
            db.Operations.Add(op);
        }

        audit.Write(AuditActions.OperationCreated, nameof(Customer), customer.Id, new { customer.Name, req.OpeningBalance });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (retryOnRace && db.IsUniqueViolation(ex))
        {
            db.ClearTracking();
            // A concurrent request with the same key (or phone) won the race: replay once, the second pass reports the real outcome.
            return await CreateCoreAsync(req, idempotencyKey, retryOnRace: false, ct);
        }

        return (await ToDtoAsync(customer, shop, ct), true);
    }

    public async Task<CustomerDto> UpdateAsync(Guid id, SaveCustomerRequest req, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var customer = await FindAsync(id, ct);
        customer.Update(req.Name, req.Phone, req.DebtLimit, req.Note);
        customer.SetNotificationPreferences(req.NotificationsConsent, req.Language ?? customer.Language);
        await EnsurePhoneUniqueAsync(customer.Phone, id, ct);
        await db.SaveChangesAsync(ct);
        return await ToDtoAsync(customer, await db.GetShopAsync(current.ShopId, ct), ct);
    }

    public async Task ArchiveAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var customer = await FindAsync(id, ct);
        customer.Archive();
        audit.Write(AuditActions.CustomerArchived, nameof(Customer), id);
        await db.SaveChangesAsync(ct);
    }

    public async Task RestoreAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var customer = await FindAsync(id, ct);
        await EnsurePhoneUniqueAsync(customer.Phone, id, ct);
        customer.Restore();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Credit score built from the debt journal; reversed entries and their reversals are ignored.</summary>
    public async Task<CustomerCreditDto> CreditAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var customer = await FindAsync(id, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var rows = await db.Operations.AsNoTracking()
            .Where(o => o.CustomerId == id && o.DebtDelta != 0)
            .Select(o => new { o.Id, o.CreatedAt, o.DebtDelta, o.ReversedOperationId })
            .ToListAsync(ct);
        var reversed = rows.Where(r => r.ReversedOperationId != null).Select(r => r.ReversedOperationId!.Value).ToHashSet();
        var history = rows.Where(r => r.ReversedOperationId == null && !reversed.Contains(r.Id))
            .Select(r => new DebtEvent(r.CreatedAt, r.DebtDelta));
        var limit = customer.EffectiveLimit(shop.DefaultDebtLimit);
        var a = CreditScoring.Evaluate(history, limit, clock.UtcNow);
        return new CustomerCreditDto(a.Score, a.Grade.ToString(), a.RecommendedLimit, limit, a.TotalBorrowed, a.TotalRepaid,
            a.AverageDaysToRepay, a.OldestOpenDebtDays, a.DaysSinceLastRepayment, a.PeakBalance, a.Reasons);
    }

    /// <summary>Statement (акт сверки): opening balance before the period + running balance per entry.</summary>
    public async Task<CustomerStatementDto> StatementAsync(Guid id, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        current.Require(Permission.CustomersView);
        var customer = await FindAsync(id, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var tz = BusinessClock.Resolve(shop.TimeZoneId);
        var today = BusinessClock.LocalDate(clock.UtcNow, tz);
        var (fromUtc, toUtc) = BusinessClock.ToUtcRange(from ?? today.AddDays(-30), to ?? today, tz);

        var opening = await db.Operations.Where(o => o.CustomerId == id && o.CreatedAt < fromUtc).SumAsync(o => o.DebtDelta, ct);
        var ops = await db.Operations.AsNoTracking()
            .Where(o => o.CustomerId == id && o.CreatedAt >= fromUtc && o.CreatedAt < toUtc && o.DebtDelta != 0)
            .OrderBy(o => o.CreatedAt).ThenBy(o => o.Id).ToListAsync(ct);

        var running = opening;
        var balances = new Dictionary<Guid, decimal>();
        foreach (var op in ops)
        {
            running += op.DebtDelta;
            balances[op.Id] = running;
        }

        var dtos = await OperationMapper.ToDtosAsync(db, current, ops, shop.SellerReversalWindowHours, clock.UtcNow, ct, balances);
        dtos.Reverse();
        return new CustomerStatementDto(await ToDtoAsync(customer, shop, ct), opening, running, dtos);
    }

    private async Task<Customer> FindAsync(Guid id, CancellationToken ct) =>
        await db.Customers.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.CustomerNotFound);

    private async Task EnsurePhoneUniqueAsync(string? phone, Guid? exceptId, CancellationToken ct)
    {
        if (phone is not null && await db.Customers.AnyAsync(c => c.Phone == phone && !c.IsArchived && c.Id != exceptId, ct))
        {
            throw DomainException.Conflict(ErrorCodes.CustomerPhoneDuplicate);
        }
    }

    private async Task<HashSet<Guid>> LinkedSetAsync(List<Guid> ids, CancellationToken ct) =>
        (await db.TelegramLinks.Where(l => ids.Contains(l.CustomerId) && l.ChatId != null && l.PhoneVerified && l.StoppedAt == null)
            .Select(l => l.CustomerId).ToListAsync(ct)).ToHashSet();

    private async Task<CustomerDto> ToDtoAsync(Customer c, Shop shop, CancellationToken ct)
    {
        var linked = await LinkedSetAsync([c.Id], ct);
        return new CustomerDto(c.Id, c.Name, c.Phone, c.Balance, c.DebtLimit, c.EffectiveLimit(shop.DefaultDebtLimit), c.Note,
            c.LastOperationAt, c.DebtSince, c.LastReminderAt, c.NotificationsConsent, c.Language, linked.Contains(c.Id), c.IsArchived, c.CreatedAt);
    }
}
