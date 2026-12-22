using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Inventory;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Sales;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Infrastructure.Persistence;

/// <summary>
/// Relational mapping: keys, aggregates, precision, optimistic concurrency (xmin), foreign keys and indexes.
/// Column/table names are converted to snake_case afterwards by <see cref="SnakeCaseNaming"/>.
/// </summary>
internal static class ModelConfiguration
{
    private static readonly HashSet<string> QuantityProperties =
        ["Quantity", "QuantityDelta", "InitialQuantity", "Remaining", "ReceivedQuantity", "ReturnedQuantity", "SystemQuantity", "CountedQuantity", "MinStock"];

    private static readonly HashSet<string> CostProperties = ["UnitCost", "AverageCost", "LastPurchasePrice", "OldPrice", "NewPrice"];

    private static readonly HashSet<string> RateProperties = ["Rate", "DeductionRate"];

    private static readonly HashSet<string> LongTextProperties =
        ["Comment", "Note", "Reason", "Address", "DiscountReason", "ReversalReason", "CloseComment", "LastError", "UserAgent"];

    public static void Configure(ModelBuilder b)
    {
        ConfigureKeys(b);
        ConfigureAggregates(b);
        ConfigureConcurrency(b);
        ConfigureForeignKeys(b);
        ConfigureIndexes(b);
        ConfigureColumns(b);
    }

    private static void ConfigureKeys(ModelBuilder b)
    {
        b.Entity<ShopMember>().HasKey(x => new { x.ShopId, x.UserId });
        b.Entity<StockLevel>().HasKey(x => new { x.WarehouseId, x.ProductId });
        b.Entity<DocumentCounter>().HasKey(x => new { x.ShopId, x.Kind });
        b.Entity<TelegramChatState>().HasKey(x => x.ChatId);
        b.Entity<TelegramChatState>().Property(x => x.ChatId).ValueGeneratedNever();
    }

    private static void ConfigureAggregates(ModelBuilder b)
    {
        b.Entity<Sale>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.SaleId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Payments).WithOne().HasForeignKey(p => p.SaleId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
            e.Navigation(x => x.Payments).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<SaleLine>().ToTable("SaleLines");
        b.Entity<SalePayment>().ToTable("SalePayments");

        b.Entity<SaleReturn>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.SaleReturnId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<SaleReturnLine>().ToTable("SaleReturnLines");

        b.Entity<PurchaseOrder>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.PurchaseOrderId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<PurchaseOrderLine>().ToTable("PurchaseOrderLines");

        b.Entity<GoodsReceipt>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.GoodsReceiptId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<GoodsReceiptLine>().ToTable("GoodsReceiptLines");

        b.Entity<StockDocument>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.StockDocumentId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<StockDocumentLine>().ToTable("StockDocumentLines");

        b.Entity<StockTransfer>(e =>
        {
            e.HasMany(x => x.Lines).WithOne().HasForeignKey(l => l.StockTransferId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
        });
        b.Entity<StockTransferLine>().ToTable("StockTransferLines");
    }

    private static void ConfigureConcurrency(ModelBuilder b)
    {
        // PostgreSQL system column xmin is the row version (changes on every UPDATE).
        b.Entity<Customer>().Property(x => x.Version).IsRowVersion().HasColumnName("xmin");
        b.Entity<Supplier>().Property(x => x.Version).IsRowVersion().HasColumnName("xmin");
        b.Entity<StockLevel>().Property(x => x.Version).IsRowVersion().HasColumnName("xmin");
    }

    private static void ConfigureForeignKeys(ModelBuilder b)
    {
        // Every tenant row belongs to an existing shop.
        foreach (var type in b.Model.GetEntityTypes().Where(t => typeof(ITenantEntity).IsAssignableFrom(t.ClrType)).ToList())
        {
            b.Entity(type.ClrType).HasOne(typeof(Shop)).WithMany().HasForeignKey(nameof(ITenantEntity.ShopId)).OnDelete(DeleteBehavior.Restrict);
        }

        Fk<Warehouse, Branch>(b, nameof(Warehouse.BranchId));
        Fk<ShopMember, User>(b, nameof(ShopMember.UserId));
        Fk<RefreshToken, User>(b, nameof(RefreshToken.UserId));
        Fk<RefreshToken, Shop>(b, nameof(RefreshToken.ShopId));
        Fk<AuditLog, Shop>(b, nameof(AuditLog.ShopId));

        Fk<Category, Category>(b, nameof(Category.ParentId));
        Fk<Product, Category>(b, nameof(Product.CategoryId));
        Fk<ProductPriceHistory, Product>(b, nameof(ProductPriceHistory.ProductId));
        Fk<ProductPhoto, Product>(b, nameof(ProductPhoto.ProductId));
        Fk<StockLevel, Product>(b, nameof(StockLevel.ProductId));
        Fk<StockLevel, Warehouse>(b, nameof(StockLevel.WarehouseId));
        Fk<StockLot, Product>(b, nameof(StockLot.ProductId));
        Fk<StockLot, Warehouse>(b, nameof(StockLot.WarehouseId));
        Fk<StockMovement, Product>(b, nameof(StockMovement.ProductId));
        Fk<StockMovement, Warehouse>(b, nameof(StockMovement.WarehouseId));
        Fk<StockMovement, StockLot>(b, nameof(StockMovement.LotId));

        Fk<PurchaseOrder, Supplier>(b, nameof(PurchaseOrder.SupplierId));
        Fk<PurchaseOrder, Warehouse>(b, nameof(PurchaseOrder.WarehouseId));
        Fk<PurchaseOrderLine, Product>(b, nameof(PurchaseOrderLine.ProductId));
        Fk<GoodsReceipt, Warehouse>(b, nameof(GoodsReceipt.WarehouseId));
        Fk<GoodsReceipt, Supplier>(b, nameof(GoodsReceipt.SupplierId));
        Fk<GoodsReceipt, PurchaseOrder>(b, nameof(GoodsReceipt.PurchaseOrderId));
        Fk<GoodsReceiptLine, Product>(b, nameof(GoodsReceiptLine.ProductId));
        Fk<StockDocument, Warehouse>(b, nameof(StockDocument.WarehouseId));
        Fk<StockDocument, Supplier>(b, nameof(StockDocument.SupplierId));
        Fk<StockDocumentLine, Product>(b, nameof(StockDocumentLine.ProductId));
        Fk<StockTransfer, Warehouse>(b, nameof(StockTransfer.FromWarehouseId));
        Fk<StockTransfer, Warehouse>(b, nameof(StockTransfer.ToWarehouseId));
        Fk<StockTransferLine, Product>(b, nameof(StockTransferLine.ProductId));

        Fk<MoneyAccount, Branch>(b, nameof(MoneyAccount.BranchId));
        Fk<PaymentMethod, MoneyAccount>(b, nameof(PaymentMethod.MoneyAccountId));
        Fk<DeductionRule, PaymentMethod>(b, nameof(DeductionRule.PaymentMethodId));

        Fk<Operation, Branch>(b, nameof(Operation.BranchId));
        Fk<Operation, Customer>(b, nameof(Operation.CustomerId));
        Fk<Operation, Supplier>(b, nameof(Operation.SupplierId));
        Fk<Operation, MoneyAccount>(b, nameof(Operation.MoneyAccountId));
        Fk<Operation, PaymentMethod>(b, nameof(Operation.PaymentMethodId));
        Fk<Operation, Operation>(b, nameof(Operation.ReversedOperationId));
        Fk<Operation, Sale>(b, nameof(Operation.SaleId));
        Fk<Operation, SaleReturn>(b, nameof(Operation.SaleReturnId));
        Fk<Operation, GoodsReceipt>(b, nameof(Operation.GoodsReceiptId));
        Fk<Operation, CashShift>(b, nameof(Operation.CashShiftId));
        Fk<Operation, ExpenseCategory>(b, nameof(Operation.ExpenseCategoryId));
        Fk<Operation, User>(b, nameof(Operation.CreatedBy));

        Fk<Sale, Branch>(b, nameof(Sale.BranchId));
        Fk<Sale, Warehouse>(b, nameof(Sale.WarehouseId));
        Fk<Sale, Customer>(b, nameof(Sale.CustomerId));
        Fk<Sale, CashShift>(b, nameof(Sale.CashShiftId));
        Fk<SaleLine, Product>(b, nameof(SaleLine.ProductId));
        Fk<SalePayment, PaymentMethod>(b, nameof(SalePayment.PaymentMethodId));
        Fk<SaleReturn, Sale>(b, nameof(SaleReturn.SaleId));
        Fk<SaleReturn, PaymentMethod>(b, nameof(SaleReturn.RefundPaymentMethodId));
        Fk<SaleReturn, CashShift>(b, nameof(SaleReturn.CashShiftId));
        Fk<SaleReturnLine, SaleLine>(b, nameof(SaleReturnLine.SaleLineId));
        Fk<SaleReturnLine, Product>(b, nameof(SaleReturnLine.ProductId));
        Fk<CashShift, Branch>(b, nameof(CashShift.BranchId));
        Fk<CashShift, User>(b, nameof(CashShift.UserId));
        Fk<CashShift, MoneyAccount>(b, nameof(CashShift.MoneyAccountId));

        Fk<TelegramLink, Customer>(b, nameof(TelegramLink.CustomerId));
        Fk<Notification, Customer>(b, nameof(Notification.CustomerId));
        Fk<SyncCommand, User>(b, nameof(SyncCommand.UserId));
        Fk<SupportTicket, User>(b, nameof(SupportTicket.CreatedBy));
        Fk<SupportTicket, User>(b, nameof(SupportTicket.RepliedBy));
        Fk<PartnerApiKey, User>(b, nameof(PartnerApiKey.CreatedBy));
    }

    private static void ConfigureIndexes(ModelBuilder b)
    {
        b.Entity<User>().HasIndex(x => x.Phone).IsUnique();
        b.Entity<RefreshToken>().HasIndex(x => x.TokenHash).IsUnique();
        b.Entity<RefreshToken>().HasIndex(x => x.FamilyId);

        b.Entity<Customer>().HasIndex(x => new { x.ShopId, x.Phone }).IsUnique().HasFilter("phone IS NOT NULL AND NOT is_archived"); // archived customers release their phone (restore re-checks)
        b.Entity<Customer>().HasIndex(x => new { x.ShopId, x.Name });
        b.Entity<Customer>().HasIndex(x => new { x.ShopId, x.CreationKey }).IsUnique().HasFilter("creation_key IS NOT NULL");
        b.Entity<Supplier>().HasIndex(x => new { x.ShopId, x.Name });

        // Idempotency: one business effect per (shop, key).
        b.Entity<Operation>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();
        b.Entity<Sale>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();
        b.Entity<SaleReturn>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();
        b.Entity<GoodsReceipt>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();
        b.Entity<StockDocument>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();
        b.Entity<StockTransfer>().HasIndex(x => new { x.ShopId, x.IdempotencyKey }).IsUnique();

        // An operation can be reversed at most once.
        b.Entity<Operation>().HasIndex(x => x.ReversedOperationId).IsUnique().HasFilter("reversed_operation_id IS NOT NULL");
        b.Entity<Operation>().HasIndex(x => new { x.ShopId, x.OccurredAt });
        b.Entity<Operation>().HasIndex(x => new { x.CustomerId, x.OccurredAt });
        b.Entity<Operation>().HasIndex(x => new { x.SupplierId, x.OccurredAt });

        // Human-readable document numbers.
        b.Entity<Sale>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<SaleReturn>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<GoodsReceipt>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<StockDocument>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<StockTransfer>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<PurchaseOrder>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<Invoice>().HasIndex(x => new { x.ShopId, x.Number }).IsUnique();
        b.Entity<Sale>().HasIndex(x => new { x.ShopId, x.CreatedAt });

        b.Entity<Product>().HasIndex(x => new { x.ShopId, x.Sku }).IsUnique().HasFilter("sku IS NOT NULL");
        b.Entity<Product>().HasIndex(x => new { x.ShopId, x.Barcode }).IsUnique().HasFilter("barcode IS NOT NULL");
        b.Entity<Product>().HasIndex(x => new { x.ShopId, x.Name });
        b.Entity<StockLot>().HasIndex(x => new { x.WarehouseId, x.ProductId, x.ExpiryDate });
        b.Entity<StockMovement>().HasIndex(x => new { x.ShopId, x.ProductId, x.CreatedAt });
        b.Entity<ProductPriceHistory>().HasIndex(x => new { x.ProductId, x.ChangedAt });
        b.Entity<ProductPhoto>().HasIndex(x => x.ProductId).IsUnique();
        b.Entity<ProductPhoto>().Property(x => x.ContentType).HasMaxLength(32);

        b.Entity<TelegramLink>().HasIndex(x => x.InviteCodeHash).IsUnique().HasFilter("invite_code_hash IS NOT NULL");
        b.Entity<TelegramLink>().HasIndex(x => x.ChatId);
        b.Entity<Notification>().HasIndex(x => new { x.ShopId, x.DedupKey }).IsUnique();
        b.Entity<Notification>().HasIndex(x => new { x.Status, x.NextAttemptAt });

        b.Entity<AuditLog>().HasIndex(x => new { x.ShopId, x.CreatedAt });
        b.Entity<SupportTicket>().HasIndex(x => new { x.ShopId, x.CreatedAt });
        b.Entity<SupportTicket>().HasIndex(x => new { x.Status, x.CreatedAt });
        b.Entity<SupportTicket>().Property(x => x.Subject).HasMaxLength(SupportTicket.SubjectMaxLength);
        b.Entity<SupportTicket>().Property(x => x.Message).HasMaxLength(SupportTicket.MessageMaxLength);
        b.Entity<SupportTicket>().Property(x => x.Reply).HasMaxLength(SupportTicket.MessageMaxLength);
        b.Entity<PartnerApiKey>().HasIndex(x => x.KeyHash).IsUnique();
        b.Entity<PartnerApiKey>().HasIndex(x => new { x.ShopId, x.CreatedAt });
        b.Entity<PartnerApiKey>().Property(x => x.Name).HasMaxLength(PartnerApiKey.NameMaxLength);
        b.Entity<PartnerApiKey>().Property(x => x.Prefix).HasMaxLength(16);
        b.Entity<PartnerApiKey>().Property(x => x.KeyHash).HasMaxLength(64);
        b.Entity<Subscription>().HasIndex(x => x.ShopId).IsUnique();
        b.Entity<SyncCommand>().HasIndex(x => new { x.ShopId, x.DeviceId, x.ClientCommandId }).IsUnique();

        // One open shift per user.
        b.Entity<CashShift>().HasIndex(x => new { x.ShopId, x.UserId }).IsUnique().HasFilter("status = 'Open'");

        b.Entity<PaymentMethod>().HasIndex(x => new { x.ShopId, x.Code }).IsUnique();
        b.Entity<ExpenseCategory>().HasIndex(x => new { x.ShopId, x.Code }).IsUnique();
        b.Entity<DeductionRule>().HasIndex(x => new { x.PaymentMethodId, x.ValidFrom }).IsUnique();
    }

    private static void ConfigureColumns(ModelBuilder b)
    {
        b.Entity<AuditLog>().Property(x => x.Data).HasColumnType("jsonb");
        b.Entity<Notification>().Property(x => x.Text).HasMaxLength(4000);
        b.Entity<Shop>().Property(x => x.ReminderTemplate).HasMaxLength(1000);
        b.Entity<User>().Property(x => x.PasswordHash).HasMaxLength(500);

        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                // Ids are generated client-side (UUID v7): new children added to tracked aggregates must be inserted, not updated.
                if (property.Name == nameof(Entity.Id) && property.ClrType == typeof(Guid))
                {
                    property.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }

                var type = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
                if (type == typeof(decimal))
                {
                    if (QuantityProperties.Contains(property.Name))
                    {
                        property.SetPrecision(14);
                        property.SetScale(3);
                    }
                    else if (CostProperties.Contains(property.Name))
                    {
                        property.SetPrecision(14);
                        property.SetScale(4);
                    }
                    else if (RateProperties.Contains(property.Name))
                    {
                        property.SetPrecision(7);
                        property.SetScale(4);
                    }
                }
                else if (type == typeof(string) && LongTextProperties.Contains(property.Name))
                {
                    property.SetMaxLength(500);
                }
            }
        }
    }

    private static void Fk<TDependent, TPrincipal>(ModelBuilder b, string property)
        where TDependent : class
        where TPrincipal : class =>
        b.Entity<TDependent>().HasOne<TPrincipal>().WithMany().HasForeignKey(property).OnDelete(DeleteBehavior.Restrict);
}
