using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace HisobNavo.Application.Abstractions;

/// <summary>Persistence port. Tenant query filters are applied by the implementation.</summary>
public interface IAppDbContext
{
    DbSet<Shop> Shops { get; }
    DbSet<Branch> Branches { get; }
    DbSet<Warehouse> Warehouses { get; }
    DbSet<DocumentCounter> DocumentCounters { get; }
    DbSet<User> Users { get; }
    DbSet<ShopMember> ShopMembers { get; }
    DbSet<RefreshToken> RefreshTokens { get; }
    DbSet<Customer> Customers { get; }
    DbSet<Supplier> Suppliers { get; }
    DbSet<MoneyAccount> MoneyAccounts { get; }
    DbSet<PaymentMethod> PaymentMethods { get; }
    DbSet<DeductionRule> DeductionRules { get; }
    DbSet<ExpenseCategory> ExpenseCategories { get; }
    DbSet<Operation> Operations { get; }
    DbSet<Category> Categories { get; }
    DbSet<Product> Products { get; }
    DbSet<ProductPriceHistory> ProductPriceHistory { get; }
    DbSet<ProductPhoto> ProductPhotos { get; }
    DbSet<StockLevel> StockLevels { get; }
    DbSet<StockLot> StockLots { get; }
    DbSet<StockMovement> StockMovements { get; }
    DbSet<PurchaseOrder> PurchaseOrders { get; }
    DbSet<GoodsReceipt> GoodsReceipts { get; }
    DbSet<StockDocument> StockDocuments { get; }
    DbSet<StockTransfer> StockTransfers { get; }
    DbSet<Sale> Sales { get; }
    DbSet<SaleReturn> SaleReturns { get; }
    DbSet<CashShift> CashShifts { get; }
    DbSet<TelegramLink> TelegramLinks { get; }
    DbSet<TelegramChatState> TelegramChatStates { get; }
    DbSet<Notification> Notifications { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<Subscription> Subscriptions { get; }
    DbSet<Invoice> Invoices { get; }
    DbSet<SupportTicket> SupportTickets { get; }
    DbSet<PartnerApiKey> PartnerApiKeys { get; }
    DbSet<SyncCommand> SyncCommands { get; }
    DbSet<AssistantQuery> AssistantQueries { get; }

    Task<int> SaveChangesAsync(CancellationToken ct = default);

    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct = default);

    /// <summary>True if the exception is a unique-constraint violation (used for idempotency races).</summary>
    bool IsUniqueViolation(DbUpdateException ex);

    void ClearTracking();
}

/// <summary>Authenticated principal for the current request (or a system context for background jobs).</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }
    bool IsSystem { get; }
    Guid UserId { get; }
    Guid ShopId { get; }
    ShopRole Role { get; }
    IReadOnlyList<Guid> BranchIds { get; }
    string? Ip { get; }
    string? UserAgent { get; }
    bool Has(Permission permission);
}

/// <summary>Mutable implementation populated by the API from JWT claims or switched to system mode in background jobs.</summary>
public sealed class CurrentUser : ICurrentUser
{
    private IReadOnlySet<Permission> _permissions = new HashSet<Permission>();

    public bool IsAuthenticated { get; private set; }
    public bool IsSystem { get; private set; }
    public Guid UserId { get; private set; }
    public Guid ShopId { get; private set; }
    public ShopRole Role { get; private set; }
    public IReadOnlyList<Guid> BranchIds { get; private set; } = [];
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }

    public bool Has(Permission permission) => IsSystem || _permissions.Contains(permission);

    public void Set(Guid userId, Guid shopId, ShopRole role, IReadOnlyList<Guid> branchIds)
    {
        UserId = userId;
        ShopId = shopId;
        Role = role;
        BranchIds = branchIds;
        IsAuthenticated = true;
        _permissions = RolePermissions.For(role);
    }

    /// <summary>System context: bypasses tenant filters. Only for background jobs and bot handling.</summary>
    public void SetSystem()
    {
        IsSystem = true;
        IsAuthenticated = false;
    }

    /// <summary>Acts inside one tenant from a background job (e.g. bot reading a customer's shop).</summary>
    public void SetSystemForShop(Guid shopId)
    {
        IsSystem = false;
        IsAuthenticated = false;
        ShopId = shopId;
        _permissions = new HashSet<Permission>();
    }
}

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Row-level pessimistic locks (SELECT ... FOR UPDATE) inside the current transaction.</summary>
public interface ILockService
{
    Task<Customer?> CustomerForUpdateAsync(Guid shopId, Guid customerId, CancellationToken ct);

    Task<Supplier?> SupplierForUpdateAsync(Guid shopId, Guid supplierId, CancellationToken ct);

    /// <summary>Locks the sale row (serializes concurrent returns of one sale). Lock order: sale → customer → stock.</summary>
    Task LockSaleAsync(Guid shopId, Guid saleId, CancellationToken ct);

    /// <summary>Ensures stock rows exist and locks them in a stable order (by product id) to avoid deadlocks.</summary>
    Task<IReadOnlyDictionary<Guid, StockLevel>> StockForUpdateAsync(Guid shopId, Guid warehouseId, IEnumerable<Guid> productIds, CancellationToken ct);

    Task<IReadOnlyList<StockLot>> LotsForUpdateAsync(Guid shopId, Guid warehouseId, IEnumerable<Guid> productIds, CancellationToken ct);
}

public interface IDocumentNumberService
{
    /// <summary>Atomic per-shop sequence, e.g. SALE-000042.</summary>
    Task<string> NextAsync(Guid shopId, string kind, CancellationToken ct);
}

public interface IAuditWriter
{
    /// <summary>Adds an audit entry to the current unit of work (committed with the business change).</summary>
    void Write(string action, string entityType, Guid? entityId, object? data = null, Guid? shopId = null);
}

public interface IFeatureGate
{
    Task<PlanCode> GetEffectivePlanAsync(Guid shopId, CancellationToken ct);

    Task EnsureFeatureAsync(PlanFeature feature, CancellationToken ct);

    Task<bool> HasFeatureAsync(PlanFeature feature, CancellationToken ct);

    Task EnsureSellerLimitAsync(CancellationToken ct);

    Task EnsureBranchLimitAsync(CancellationToken ct);

    Task EnsureProductLimitAsync(int adding, CancellationToken ct);
}

public interface ITokenService
{
    (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(User user, ShopMember member);
}

public sealed record TelegramSendResult(bool Success, bool Permanent, string? Error);

public interface ITelegramClient
{
    bool IsConfigured { get; }

    string? BotUsername { get; }

    Task<TelegramSendResult> SendMessageAsync(long chatId, string text, object? replyMarkup, CancellationToken ct);
}

public sealed record ExcelSheet(string Name, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<object?>> Rows);

public interface IExcelService
{
    byte[] Write(IReadOnlyList<ExcelSheet> sheets);

    /// <summary>Reads the first sheet: header row → column names; returns rows as dictionaries (case-insensitive keys).</summary>
    IReadOnlyList<IReadOnlyDictionary<string, string?>> Read(Stream stream, int maxRows);
}
