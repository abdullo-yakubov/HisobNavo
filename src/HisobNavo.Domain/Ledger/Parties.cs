using HisobNavo.Domain.Common;
using HisobNavo.Domain.Shops;

namespace HisobNavo.Domain.Ledger;

/// <summary>Customer of a shop. Balance &gt; 0 means debt (nasiya), &lt; 0 means advance.</summary>
public sealed class Customer : Entity, ITenantEntity
{
    private Customer() { }

    public Customer(Guid shopId, string name, string? phone, decimal? debtLimit, DateTimeOffset now, Guid? creationKey = null)
    {
        ShopId = shopId;
        CreatedAt = now;
        CreationKey = creationKey;
        Update(name, phone, debtLimit, null);
    }

    public Guid ShopId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Phone { get; private set; }
    public decimal? DebtLimit { get; private set; }
    public decimal Balance { get; private set; }
    public DateTimeOffset? LastOperationAt { get; private set; }
    public DateTimeOffset? DebtSince { get; private set; }
    public DateTimeOffset? LastReminderAt { get; private set; }
    public bool NotificationsConsent { get; private set; }
    public string Language { get; private set; } = Languages.Tajik;
    public string? Note { get; private set; }
    public bool IsArchived { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Idempotency key of the create request (offline sync / retries must not duplicate customers).</summary>
    public Guid? CreationKey { get; private set; }
    public uint Version { get; private set; }

    public void Update(string name, string? phone, decimal? debtLimit, string? note)
    {
        Name = Guard.Required(name);
        Phone = Common.Phone.NormalizeOptional(phone);
        DebtLimit = debtLimit is null ? null : Money.EnsureNonNegative(debtLimit.Value);
        Note = Guard.Optional(note);
    }

    public void SetNotificationPreferences(bool consent, string language)
    {
        NotificationsConsent = consent;
        Language = Languages.Normalize(language);
    }

    /// <summary>Applies a signed debt delta in the same transaction as the journal entry.</summary>
    public void ApplyDebtDelta(decimal delta, DateTimeOffset at)
    {
        var wasInDebt = Balance > 0;
        Balance += delta;
        LastOperationAt = at;
        if (Balance > 0 && !wasInDebt)
        {
            DebtSince = at;
        }
        else if (Balance <= 0)
        {
            DebtSince = null;
        }
    }

    /// <summary>Effective limit: own limit or shop default; null = unlimited.</summary>
    public decimal? EffectiveLimit(decimal? shopDefault) => DebtLimit ?? shopDefault;

    public void MarkReminded(DateTimeOffset now) => LastReminderAt = now;

    public bool CanRemind(DateTimeOffset now) => LastReminderAt is null || now - LastReminderAt >= TimeSpan.FromHours(24);

    public void Archive()
    {
        if (Balance != 0)
        {
            throw DomainException.Conflict(ErrorCodes.CustomerBalanceNotZero);
        }

        IsArchived = true;
    }

    public void Restore() => IsArchived = false;
}

/// <summary>Supplier. Balance &gt; 0 means the shop owes the supplier.</summary>
public sealed class Supplier : Entity, ITenantEntity
{
    private Supplier() { }

    public Supplier(Guid shopId, string name, string? phone, int? paymentTermDays, string? note, DateTimeOffset now)
    {
        ShopId = shopId;
        CreatedAt = now;
        Update(name, phone, paymentTermDays, note);
    }

    public Guid ShopId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Phone { get; private set; }
    public int? PaymentTermDays { get; private set; }
    public string? Note { get; private set; }
    public decimal Balance { get; private set; }
    public DateTimeOffset? LastOperationAt { get; private set; }
    public bool IsArchived { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public uint Version { get; private set; }

    public void Update(string name, string? phone, int? paymentTermDays, string? note)
    {
        Name = Guard.Required(name);
        Phone = Common.Phone.NormalizeOptional(phone);
        PaymentTermDays = paymentTermDays is < 0 or > 365 ? throw new DomainException(ErrorCodes.ValidationFailed) : paymentTermDays;
        Note = Guard.Optional(note);
    }

    public void ApplyDebtDelta(decimal delta, DateTimeOffset at)
    {
        Balance += delta;
        LastOperationAt = at;
    }

    public void Archive()
    {
        if (Balance != 0)
        {
            throw DomainException.Conflict(ErrorCodes.SupplierBalanceNotZero);
        }

        IsArchived = true;
    }
}

public enum MoneyAccountKind
{
    Cash = 1,
    Bank = 2,
    Wallet = 3,
}

/// <summary>Cash register, bank account or e-wallet. Balance is always derived from the journal.</summary>
public sealed class MoneyAccount : Entity, ITenantEntity
{
    private MoneyAccount() { }

    public MoneyAccount(Guid shopId, Guid branchId, string name, MoneyAccountKind kind)
    {
        ShopId = shopId;
        BranchId = branchId;
        Name = Guard.Required(name);
        Kind = kind;
    }

    public Guid ShopId { get; private set; }
    public Guid BranchId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public MoneyAccountKind Kind { get; private set; }
    public bool IsActive { get; private set; } = true;

    public void Update(string name, bool isActive)
    {
        Name = Guard.Required(name);
        IsActive = isActive;
    }
}

public static class PaymentMethodCodes
{
    public const string Cash = "Cash";
    public const string Card = "Card";
    public const string Wallet = "Wallet";
    public const string Qr = "Qr";
}

/// <summary>Shop-level payment method directory. Deduction rules are effective-dated and copied into each operation.</summary>
public sealed class PaymentMethod : Entity, ITenantEntity
{
    private PaymentMethod() { }

    public PaymentMethod(Guid shopId, string code, string name, Guid moneyAccountId, bool isCash, bool autoDeduction, int sortOrder)
    {
        ShopId = shopId;
        Code = Guard.Required(code, maxLength: 40);
        Name = Guard.Required(name);
        MoneyAccountId = moneyAccountId;
        IsCash = isCash;
        AutoDeduction = autoDeduction;
        SortOrder = sortOrder;
    }

    public Guid ShopId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public Guid MoneyAccountId { get; private set; }
    public bool IsCash { get; private set; }
    public bool AutoDeduction { get; private set; }
    public bool IsActive { get; private set; } = true;
    public int SortOrder { get; private set; }

    public void Update(string name, Guid moneyAccountId, bool autoDeduction, bool isActive, int sortOrder)
    {
        Name = Guard.Required(name);
        MoneyAccountId = moneyAccountId;
        AutoDeduction = autoDeduction;
        IsActive = isActive;
        SortOrder = sortOrder;
    }
}

public enum DeductionKind
{
    Commission = 1,
    TaxWithholding = 2,
    Other = 3,
}

/// <summary>
/// Effective-dated deduction for a payment method (provider commission or a confirmed withholding).
/// No rate is hard-coded: the owner configures it after official confirmation.
/// </summary>
public sealed class DeductionRule : Entity, ITenantEntity
{
    public const decimal MaxRate = 0.5m;

    private DeductionRule() { }

    public DeductionRule(Guid shopId, Guid paymentMethodId, DeductionKind kind, decimal rate, DateOnly validFrom, string? note, Guid createdBy, DateTimeOffset now)
    {
        if (rate < 0 || rate > MaxRate || Math.Round(rate, 4) != rate)
        {
            throw new DomainException(ErrorCodes.RateInvalid);
        }

        ShopId = shopId;
        PaymentMethodId = paymentMethodId;
        Kind = kind;
        Rate = rate;
        ValidFrom = validFrom;
        Note = Guard.Optional(note);
        CreatedBy = createdBy;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid PaymentMethodId { get; private set; }
    public DeductionKind Kind { get; private set; }
    public decimal Rate { get; private set; }
    public DateOnly ValidFrom { get; private set; }
    public string? Note { get; private set; }
    public Guid CreatedBy { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Picks the latest rule valid on <paramref name="date"/>.</summary>
    public static DeductionRule? Resolve(IEnumerable<DeductionRule> rules, DateOnly date) =>
        rules.Where(r => r.ValidFrom <= date).OrderByDescending(r => r.ValidFrom).ThenByDescending(r => r.CreatedAt).FirstOrDefault();
}

public static class ExpenseCategoryCodes
{
    public static readonly string[] Defaults = ["Rent", "Salary", "Transport", "Utilities", "Household", "Other"];
}

public sealed class ExpenseCategory : Entity, ITenantEntity
{
    private ExpenseCategory() { }

    public ExpenseCategory(Guid shopId, string code, string name)
    {
        ShopId = shopId;
        Code = Guard.Required(code, maxLength: 40);
        Name = Guard.Required(name);
    }

    public Guid ShopId { get; private set; }
    public string Code { get; private set; } = string.Empty;
    public string Name { get; private set; } = string.Empty;
    public bool IsActive { get; private set; } = true;

    public void Update(string name, bool isActive)
    {
        Name = Guard.Required(name);
        IsActive = isActive;
    }
}
