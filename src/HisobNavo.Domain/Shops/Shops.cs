using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Shops;

public static class Languages
{
    public const string Tajik = "tg";
    public const string Russian = "ru";
    public const string English = "en";
    public const string Uzbek = "uz";

    public static readonly IReadOnlySet<string> Supported = new HashSet<string> { Tajik, Russian, English, Uzbek };

    public static string Normalize(string? lang) => lang is not null && Supported.Contains(lang) ? lang : Tajik;
}

/// <summary>Tenant root. All business data is isolated by <see cref="Id"/>.</summary>
public sealed class Shop : Entity
{
    private Shop() { }

    public Shop(string name, string? address, string language, DateTimeOffset now)
    {
        Name = Guard.Required(name);
        Address = Guard.Optional(address);
        Language = Languages.Normalize(language);
        CreatedAt = now;
    }

    public string Name { get; private set; } = string.Empty;
    public string? Address { get; private set; }
    public string Language { get; private set; } = Languages.Tajik;
    public string TimeZoneId { get; private set; } = BusinessClock.DefaultTimeZoneId;
    public string CurrencyCode { get; private set; } = "TJS";
    public decimal? DefaultDebtLimit { get; private set; }
    public string? ReminderTemplate { get; private set; }
    public bool AssistantEnabled { get; private set; } = true;
    public bool AllowNegativeStock { get; private set; }
    public bool RequireShiftForSales { get; private set; }
    public int SellerReversalWindowHours { get; private set; } = 24;
    public DateTimeOffset CreatedAt { get; private set; }

    public void UpdateSettings(string name, string? address, string language, decimal? defaultDebtLimit, string? reminderTemplate,
        bool assistantEnabled, bool allowNegativeStock, bool requireShiftForSales)
    {
        Name = Guard.Required(name);
        Address = Guard.Optional(address);
        Language = Languages.Normalize(language);
        DefaultDebtLimit = defaultDebtLimit is null ? null : Money.EnsureNonNegative(defaultDebtLimit.Value);
        ReminderTemplate = Guard.Optional(reminderTemplate, 1000);
        AssistantEnabled = assistantEnabled;
        AllowNegativeStock = allowNegativeStock;
        RequireShiftForSales = requireShiftForSales;
    }
}

public sealed class Branch : Entity, ITenantEntity
{
    private Branch() { }

    public Branch(Guid shopId, string name, string? address, bool isMain)
    {
        ShopId = shopId;
        Name = Guard.Required(name);
        Address = Guard.Optional(address);
        IsMain = isMain;
    }

    public Guid ShopId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public string? Address { get; private set; }
    public bool IsMain { get; private set; }
    public bool IsActive { get; private set; } = true;

    public void Update(string name, string? address, bool isActive)
    {
        Name = Guard.Required(name);
        Address = Guard.Optional(address);
        IsActive = IsMain || isActive;
    }
}

public sealed class Warehouse : Entity, ITenantEntity
{
    private Warehouse() { }

    public Warehouse(Guid shopId, Guid branchId, string name, bool isDefault)
    {
        ShopId = shopId;
        BranchId = branchId;
        Name = Guard.Required(name);
        IsDefault = isDefault;
    }

    public Guid ShopId { get; private set; }
    public Guid BranchId { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public bool IsDefault { get; private set; }
    public bool IsActive { get; private set; } = true;

    public void Rename(string name) => Name = Guard.Required(name);
}

/// <summary>Sequential human-readable document numbers per shop and kind.</summary>
public sealed class DocumentCounter : ITenantEntity
{
    private DocumentCounter() { }

    public DocumentCounter(Guid shopId, string kind)
    {
        ShopId = shopId;
        Kind = kind;
    }

    public Guid ShopId { get; private set; }
    public string Kind { get; private set; } = string.Empty;
    public long LastNumber { get; private set; }

    public long Next() => ++LastNumber;
}

public static class DocumentKinds
{
    public const string Sale = "SALE";
    public const string SaleReturn = "RET";
    public const string GoodsReceipt = "GRN";
    public const string PurchaseOrder = "PO";
    public const string StockDocument = "STK";
    public const string StockTransfer = "TRF";
    public const string Invoice = "INV";
}
