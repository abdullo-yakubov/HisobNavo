using HisobNavo.Application.Abstractions;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace HisobNavo.Infrastructure.Persistence;

/// <summary>
/// EF Core context. Every <see cref="ITenantEntity"/> gets a global query filter by the current shop
/// (system context for background jobs bypasses it). Cross-tenant reads therefore return nothing → 404.
/// PostgreSQL Row-Level Security is a documented future hardening step (see ADR-0003).
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options, ICurrentUser current) : DbContext(options), IAppDbContext
{
    public DbSet<Shop> Shops => Set<Shop>();
    public DbSet<Branch> Branches => Set<Branch>();
    public DbSet<Warehouse> Warehouses => Set<Warehouse>();
    public DbSet<DocumentCounter> DocumentCounters => Set<DocumentCounter>();
    public DbSet<User> Users => Set<User>();
    public DbSet<ShopMember> ShopMembers => Set<ShopMember>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<MoneyAccount> MoneyAccounts => Set<MoneyAccount>();
    public DbSet<PaymentMethod> PaymentMethods => Set<PaymentMethod>();
    public DbSet<DeductionRule> DeductionRules => Set<DeductionRule>();
    public DbSet<ExpenseCategory> ExpenseCategories => Set<ExpenseCategory>();
    public DbSet<Operation> Operations => Set<Operation>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductPriceHistory> ProductPriceHistory => Set<ProductPriceHistory>();
    public DbSet<ProductPhoto> ProductPhotos => Set<ProductPhoto>();
    public DbSet<StockLevel> StockLevels => Set<StockLevel>();
    public DbSet<StockLot> StockLots => Set<StockLot>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
    public DbSet<GoodsReceipt> GoodsReceipts => Set<GoodsReceipt>();
    public DbSet<StockDocument> StockDocuments => Set<StockDocument>();
    public DbSet<StockTransfer> StockTransfers => Set<StockTransfer>();
    public DbSet<Sale> Sales => Set<Sale>();
    public DbSet<SaleReturn> SaleReturns => Set<SaleReturn>();
    public DbSet<CashShift> CashShifts => Set<CashShift>();
    public DbSet<TelegramLink> TelegramLinks => Set<TelegramLink>();
    public DbSet<TelegramChatState> TelegramChatStates => Set<TelegramChatState>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<PartnerApiKey> PartnerApiKeys => Set<PartnerApiKey>();
    public DbSet<SyncCommand> SyncCommands => Set<SyncCommand>();
    public DbSet<AssistantQuery> AssistantQueries => Set<AssistantQuery>();

    // Evaluated per query (EF parameterizes context members used in query filters).
    private bool IsSystemContext => current.IsSystem;

    private Guid CurrentShopId => current.ShopId;

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken ct = default) => Database.BeginTransactionAsync(ct);

    public bool IsUniqueViolation(DbUpdateException ex) => ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    public void ClearTracking() => ChangeTracker.Clear();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.ConfigureWarnings(w => w.Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning));

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Money: numeric(14,2). Quantities, costs and rates override this explicitly in the model.
        configurationBuilder.Properties<decimal>().HavePrecision(14, 2);
        configurationBuilder.Properties<decimal?>().HavePrecision(14, 2);
        configurationBuilder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(40);
        configurationBuilder.Properties<string>().HaveMaxLength(200);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        ModelConfiguration.Configure(b);

        foreach (var type in b.Model.GetEntityTypes().Where(t => typeof(ITenantEntity).IsAssignableFrom(t.ClrType)).Select(t => t.ClrType).ToList())
        {
            typeof(AppDbContext).GetMethod(nameof(ApplyTenantFilter), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .MakeGenericMethod(type)
                .Invoke(this, [b]);
        }

        SnakeCaseNaming.Apply(b);
    }

    private void ApplyTenantFilter<T>(ModelBuilder b)
        where T : class, ITenantEntity =>
        b.Entity<T>().HasQueryFilter(e => IsSystemContext || e.ShopId == CurrentShopId);
}
