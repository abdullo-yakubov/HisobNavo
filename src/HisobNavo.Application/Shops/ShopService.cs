using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Identity;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Shops;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Shops;

/// <summary>Shop settings and directories: members, branches, warehouses, money accounts, payment methods, deduction rules, expense categories.</summary>
public sealed class ShopService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    IFeatureGate features,
    IPasswordHasher<User> hasher)
{
    // ---------- Settings ----------
    public async Task<ShopSettingsDto> GetSettingsAsync(CancellationToken ct)
    {
        var s = await db.GetShopAsync(current.ShopId, ct);
        return new ShopSettingsDto(s.Name, s.Address, s.Language, s.DefaultDebtLimit, s.ReminderTemplate, s.AssistantEnabled, s.AllowNegativeStock, s.RequireShiftForSales);
    }

    public async Task<ShopSettingsDto> UpdateSettingsAsync(ShopSettingsDto request, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        shop.UpdateSettings(request.Name, request.Address, request.Language, request.DefaultDebtLimit, request.ReminderTemplate,
            request.AssistantEnabled, request.AllowNegativeStock, request.RequireShiftForSales);
        audit.Write(AuditActions.SettingsChanged, nameof(Shop), shop.Id, request);
        await db.SaveChangesAsync(ct);
        return await GetSettingsAsync(ct);
    }

    // ---------- Members ----------
    public async Task<IReadOnlyList<MemberDto>> MembersAsync(CancellationToken ct)
    {
        current.Require(Permission.MembersManage);
        var members = await db.ShopMembers.ToListAsync(ct);
        var ids = members.Select(m => m.UserId).ToList();
        var users = await db.Users.Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, ct);
        return members
            .OrderBy(m => m.Role).ThenBy(m => users[m.UserId].FullName)
            .Select(m => new MemberDto(m.UserId, users[m.UserId].FullName, users[m.UserId].Phone, m.Role.ToString(), m.IsActive, m.BranchIds, m.LastSeenAt))
            .ToList();
    }

    /// <summary>Adds an employee. A new user gets a temporary password; an existing user (same phone) is attached to this shop.</summary>
    public async Task<MemberDto> InviteMemberAsync(InviteMemberRequest request, CancellationToken ct)
    {
        current.Require(Permission.MembersManage);
        var role = EnumParse.Parse<ShopRole>(request.Role);
        if (role == ShopRole.Owner)
        {
            throw new DomainException(ErrorCodes.CannotChangeOwner);
        }

        await features.EnsureSellerLimitAsync(ct);
        var now = clock.UtcNow;
        var phone = Phone.Normalize(request.Phone);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
        if (user is null)
        {
            AuthService.ValidatePassword(request.TemporaryPassword, phone);
            user = new User(phone, request.FullName, Languages.Tajik, now);
            user.SetPasswordHash(hasher.HashPassword(user, request.TemporaryPassword!));
            db.Users.Add(user);
        }
        else if (await db.ShopMembers.AnyAsync(m => m.UserId == user.Id, ct))
        {
            throw DomainException.Conflict(ErrorCodes.PhoneTaken);
        }

        var branchIds = await ValidBranchIdsAsync(request.BranchIds, ct);
        var member = new ShopMember(current.ShopId, user.Id, ShopRole.Seller, now);
        member.Change(role, true, branchIds);
        db.ShopMembers.Add(member);
        audit.Write(AuditActions.MemberInvited, nameof(ShopMember), user.Id, new { Role = role.ToString(), Phone = Phone.Mask(phone) });
        await db.SaveChangesAsync(ct);
        return new MemberDto(user.Id, user.FullName, user.Phone, member.Role.ToString(), member.IsActive, member.BranchIds, null);
    }

    public async Task UpdateMemberAsync(Guid userId, UpdateMemberRequest request, CancellationToken ct)
    {
        current.Require(Permission.MembersManage);
        var member = await db.ShopMembers.FirstOrDefaultAsync(m => m.UserId == userId, ct) ?? throw DomainException.NotFound(ErrorCodes.MemberNotFound);
        var role = EnumParse.Parse<ShopRole>(request.Role);
        member.Change(role, request.IsActive, await ValidBranchIdsAsync(request.BranchIds, ct));
        if (!request.IsActive)
        {
            var now = clock.UtcNow;
            var tokens = await db.RefreshTokens.Where(t => t.UserId == userId && t.ShopId == current.ShopId && t.RevokedAt == null).ToListAsync(ct);
            tokens.ForEach(t => t.Revoke(now));
        }

        audit.Write(AuditActions.MemberChanged, nameof(ShopMember), userId, request);
        await db.SaveChangesAsync(ct);
    }

    private async Task<List<Guid>> ValidBranchIdsAsync(IReadOnlyList<Guid>? ids, CancellationToken ct)
    {
        if (ids is null || ids.Count == 0)
        {
            return [];
        }

        var valid = await db.Branches.Where(b => ids.Contains(b.Id)).Select(b => b.Id).ToListAsync(ct);
        return valid.Count == ids.Distinct().Count() ? valid : throw DomainException.NotFound(ErrorCodes.BranchNotFound);
    }

    // ---------- Branches & warehouses ----------
    public async Task<IReadOnlyList<BranchDto>> BranchesAsync(CancellationToken ct) =>
        await db.Branches.OrderByDescending(b => b.IsMain).ThenBy(b => b.Name)
            .Select(b => new BranchDto(b.Id, b.Name, b.Address, b.IsMain, b.IsActive)).ToListAsync(ct);

    public async Task<IdResponse> CreateBranchAsync(SaveBranchRequest request, CancellationToken ct)
    {
        current.Require(Permission.BranchesManage);
        await features.EnsureBranchLimitAsync(ct);
        var branch = new Branch(current.ShopId, request.Name, request.Address, isMain: false);
        db.Branches.Add(branch);
        db.Warehouses.Add(new Warehouse(current.ShopId, branch.Id, request.Name, isDefault: true));
        db.MoneyAccounts.Add(new MoneyAccount(current.ShopId, branch.Id, $"{request.Name.Trim()} — касса", MoneyAccountKind.Cash));
        await db.SaveChangesAsync(ct);
        return new IdResponse(branch.Id);
    }

    public async Task UpdateBranchAsync(Guid id, SaveBranchRequest request, CancellationToken ct)
    {
        current.Require(Permission.BranchesManage);
        var branch = await db.Branches.FirstOrDefaultAsync(b => b.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.BranchNotFound);
        branch.Update(request.Name, request.Address, request.IsActive);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<WarehouseDto>> WarehousesAsync(CancellationToken ct) =>
        await db.Warehouses.OrderBy(w => w.Name)
            .Select(w => new WarehouseDto(w.Id, w.BranchId, w.Name, w.IsDefault, w.IsActive)).ToListAsync(ct);

    public async Task<IdResponse> CreateWarehouseAsync(CreateWarehouseRequest request, CancellationToken ct)
    {
        current.Require(Permission.StockManage);
        await features.EnsureFeatureAsync(PlanFeature.Inventory, ct);
        _ = await db.Branches.FirstOrDefaultAsync(b => b.Id == request.BranchId, ct) ?? throw DomainException.NotFound(ErrorCodes.BranchNotFound);
        var warehouse = new Warehouse(current.ShopId, request.BranchId, request.Name, isDefault: false);
        db.Warehouses.Add(warehouse);
        await db.SaveChangesAsync(ct);
        return new IdResponse(warehouse.Id);
    }

    // ---------- Money accounts ----------
    public async Task<IReadOnlyList<MoneyAccountDto>> AccountsAsync(CancellationToken ct)
    {
        var accounts = await db.MoneyAccounts.OrderBy(a => a.Kind).ThenBy(a => a.Name).ToListAsync(ct);
        var balances = await db.Operations.Where(o => o.MoneyAccountId != null)
            .GroupBy(o => o.MoneyAccountId!.Value)
            .Select(g => new { g.Key, Sum = g.Sum(o => o.CashDelta) })
            .ToDictionaryAsync(x => x.Key, x => x.Sum, ct);
        return accounts.Select(a => new MoneyAccountDto(a.Id, a.BranchId, a.Name, a.Kind.ToString(), a.IsActive, balances.GetValueOrDefault(a.Id))).ToList();
    }

    public async Task<IdResponse> CreateAccountAsync(SaveMoneyAccountRequest request, CancellationToken ct)
    {
        current.Require(Permission.AccountsManage);
        _ = await db.Branches.FirstOrDefaultAsync(b => b.Id == request.BranchId, ct) ?? throw DomainException.NotFound(ErrorCodes.BranchNotFound);
        var account = new MoneyAccount(current.ShopId, request.BranchId, request.Name, EnumParse.Parse<MoneyAccountKind>(request.Kind));
        db.MoneyAccounts.Add(account);
        await db.SaveChangesAsync(ct);
        return new IdResponse(account.Id);
    }

    public async Task UpdateAccountAsync(Guid id, SaveMoneyAccountRequest request, CancellationToken ct)
    {
        current.Require(Permission.AccountsManage);
        var account = await db.MoneyAccounts.FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        account.Update(request.Name, request.IsActive);
        await db.SaveChangesAsync(ct);
    }

    // ---------- Payment methods & deduction rules ----------
    public async Task<IReadOnlyList<PaymentMethodDto>> PaymentMethodsAsync(CancellationToken ct)
    {
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var today = BusinessClock.LocalDate(clock.UtcNow, BusinessClock.Resolve(shop.TimeZoneId));
        var methods = await db.PaymentMethods.OrderBy(p => p.SortOrder).ToListAsync(ct);
        var rules = await db.DeductionRules.ToListAsync(ct);
        return methods.Select(m =>
        {
            var rule = m.AutoDeduction ? DeductionRule.Resolve(rules.Where(r => r.PaymentMethodId == m.Id), today) : null;
            return new PaymentMethodDto(m.Id, m.Code, m.Name, m.MoneyAccountId, m.IsCash, m.AutoDeduction, m.IsActive, m.SortOrder, rule?.Rate ?? 0m, rule?.Kind.ToString());
        }).ToList();
    }

    public async Task<IdResponse> CreatePaymentMethodAsync(SavePaymentMethodRequest request, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        await EnsureAccountAsync(request.MoneyAccountId, ct);
        var method = new PaymentMethod(current.ShopId, request.Code, request.Name, request.MoneyAccountId, request.IsCash, request.AutoDeduction, request.SortOrder);
        db.PaymentMethods.Add(method);
        await db.SaveChangesAsync(ct);
        return new IdResponse(method.Id);
    }

    public async Task UpdatePaymentMethodAsync(Guid id, SavePaymentMethodRequest request, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        await EnsureAccountAsync(request.MoneyAccountId, ct);
        var method = await db.PaymentMethods.FirstOrDefaultAsync(p => p.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.PaymentMethodNotFound);
        method.Update(request.Name, request.MoneyAccountId, request.AutoDeduction, request.IsActive, request.SortOrder);
        await db.SaveChangesAsync(ct);
    }

    private async Task EnsureAccountAsync(Guid accountId, CancellationToken ct)
    {
        if (!await db.MoneyAccounts.AnyAsync(a => a.Id == accountId, ct))
        {
            throw DomainException.NotFound(ErrorCodes.AccountNotFound);
        }
    }

    public async Task<IReadOnlyList<DeductionRuleDto>> DeductionRulesAsync(CancellationToken ct) =>
        await db.DeductionRules.OrderByDescending(r => r.ValidFrom).ThenByDescending(r => r.CreatedAt)
            .Select(r => new DeductionRuleDto(r.Id, r.PaymentMethodId, r.Kind.ToString(), r.Rate, r.ValidFrom, r.Note, r.CreatedAt)).ToListAsync(ct);

    /// <summary>Rules are append-only and effective-dated: past operations keep their copied rate.</summary>
    public async Task<IdResponse> CreateDeductionRuleAsync(CreateDeductionRuleRequest request, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        if (!await db.PaymentMethods.AnyAsync(p => p.Id == request.PaymentMethodId, ct))
        {
            throw DomainException.NotFound(ErrorCodes.PaymentMethodNotFound);
        }

        var rule = new DeductionRule(current.ShopId, request.PaymentMethodId, EnumParse.Parse<DeductionKind>(request.Kind), request.Rate,
            request.ValidFrom, request.Note, current.UserId, clock.UtcNow);
        db.DeductionRules.Add(rule);
        audit.Write(AuditActions.DeductionRuleChanged, nameof(DeductionRule), rule.Id, request);
        await db.SaveChangesAsync(ct);
        return new IdResponse(rule.Id);
    }

    // ---------- Expense categories ----------
    public async Task<IReadOnlyList<ExpenseCategoryDto>> ExpenseCategoriesAsync(CancellationToken ct) =>
        await db.ExpenseCategories.OrderBy(c => c.Name).Select(c => new ExpenseCategoryDto(c.Id, c.Code, c.Name, c.IsActive)).ToListAsync(ct);

    public async Task<IdResponse> CreateExpenseCategoryAsync(SaveExpenseCategoryRequest request, CancellationToken ct)
    {
        current.Require(Permission.ExpensesManage);
        var category = new ExpenseCategory(current.ShopId, request.Code, request.Name);
        db.ExpenseCategories.Add(category);
        await db.SaveChangesAsync(ct);
        return new IdResponse(category.Id);
    }

    public async Task UpdateExpenseCategoryAsync(Guid id, SaveExpenseCategoryRequest request, CancellationToken ct)
    {
        current.Require(Permission.ExpensesManage);
        var category = await db.ExpenseCategories.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.ExpenseCategoryNotFound);
        category.Update(request.Name, request.IsActive);
        await db.SaveChangesAsync(ct);
    }

    // ---------- Onboarding & audit ----------
    public async Task<OnboardingDto> OnboardingAsync(CancellationToken ct)
    {
        var steps = new List<OnboardingStep>
        {
            new("shop_profile", await db.Shops.AnyAsync(s => s.Id == current.ShopId && s.Address != null, ct)),
            new("first_customer", await db.Customers.AnyAsync(ct)),
            new("first_operation", await db.Operations.AnyAsync(ct)),
            new("deduction_rule", await db.DeductionRules.AnyAsync(ct)),
            new("first_product", await db.Products.AnyAsync(ct)),
            new("invite_member", await db.ShopMembers.CountAsync(ct) > 1),
            new("telegram_link", await db.TelegramLinks.AnyAsync(l => l.PhoneVerified, ct)),
        };
        return new OnboardingDto(steps, steps.Count(s => s.Done));
    }

    public async Task<PagedResult<AuditEntryDto>> AuditAsync(int page, int pageSize, string? action, CancellationToken ct)
    {
        current.Require(Permission.AuditView);
        var query = db.AuditLogs.Where(a => a.ShopId == current.ShopId);
        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(a => a.Action == action);
        }

        var paged = await query.OrderByDescending(a => a.CreatedAt).ToPagedAsync(page, pageSize, ct);
        var userIds = paged.Items.Where(a => a.UserId != null).Select(a => a.UserId!.Value).Distinct().ToList();
        var names = await db.Users.Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);
        var items = paged.Items.Select(a => new AuditEntryDto(a.Id, a.UserId, a.UserId is { } uid ? names.GetValueOrDefault(uid) : null,
            a.Action, a.EntityType, a.EntityId, a.Data, a.Ip, a.CreatedAt)).ToList();
        return new PagedResult<AuditEntryDto>(items, paged.Total, paged.Page, paged.PageSize);
    }
}
