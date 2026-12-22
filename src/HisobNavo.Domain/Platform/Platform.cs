using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Platform;

/// <summary>Append-only audit log. Never updated or deleted.</summary>
public sealed class AuditLog : Entity
{
    private AuditLog() { }

    public AuditLog(Guid? shopId, Guid? userId, string action, string entityType, Guid? entityId, string? data, string? ip, string? userAgent, DateTimeOffset now)
    {
        ShopId = shopId;
        UserId = userId;
        Action = action;
        EntityType = entityType;
        EntityId = entityId;
        Data = data;
        Ip = ip;
        UserAgent = userAgent is { Length: > 300 } ? userAgent[..300] : userAgent;
        CreatedAt = now;
    }

    public Guid? ShopId { get; private set; }
    public Guid? UserId { get; private set; }
    public string Action { get; private set; } = string.Empty;
    public string EntityType { get; private set; } = string.Empty;
    public Guid? EntityId { get; private set; }
    public string? Data { get; private set; }
    public string? Ip { get; private set; }
    public string? UserAgent { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

public static class AuditActions
{
    public const string Login = "auth.login";
    public const string LoginFailed = "auth.login_failed";
    public const string ShopCreated = "shop.created";
    public const string SettingsChanged = "shop.settings_changed";
    public const string MemberInvited = "member.invited";
    public const string MemberChanged = "member.changed";
    public const string OperationCreated = "operation.created";
    public const string OperationReversed = "operation.reversed";
    public const string LimitOverride = "operation.limit_override";
    public const string OverpaymentConfirmed = "operation.overpayment_confirmed";
    public const string NetEdited = "operation.net_edited";
    public const string DeductionRuleChanged = "deduction_rule.changed";
    public const string CustomerArchived = "customer.archived";
    public const string SaleCreated = "sale.created";
    public const string SaleDiscount = "sale.discount";
    public const string SaleReturned = "sale.returned";
    public const string ShiftClosed = "shift.closed";
    public const string PriceChanged = "product.price_changed";
    public const string ProductPhotoChanged = "product.photo_changed";
    public const string StockDocument = "stock.document";
    public const string TelegramLinked = "telegram.linked";
    public const string TelegramInvite = "telegram.invite";
    public const string NotificationRetry = "notification.retry";
    public const string Export = "data.export";
    public const string Import = "data.import";
    public const string PlanChanged = "billing.plan_changed";
    public const string InvoicePaid = "billing.invoice_paid";
    public const string ReconciliationMismatch = "reconciliation.mismatch";
    public const string AssistantPurchaseDraft = "assistant.purchase_draft";
    public const string SupportTicketCreated = "support.ticket_created";
    public const string SupportTicketReplied = "support.ticket_replied";
    public const string SupportTicketClosed = "support.ticket_closed";
    public const string ApiKeyCreated = "partner.api_key_created";
    public const string ApiKeyRevoked = "partner.api_key_revoked";
}

public enum PlanCode
{
    Free = 1,
    Pro = 2,
    Business = 3,

    /// <summary>Pilot period: all features, no payment.</summary>
    Pilot = 9,
}

public enum PlanFeature
{
    Debts = 1,
    Pos = 2,
    Telegram = 3,
    Inventory = 4,
    Suppliers = 5,
    AdvancedReports = 6,
    MultiBranch = 7,
    Assistant = 8,
    Export = 9,
    Import = 10,
    Offline = 11,
    PartnerApi = 12,
}

public sealed record PlanDefinition(PlanCode Code, decimal MonthlyPrice, int? MaxSellers, int? MaxBranches, int? MaxProducts, IReadOnlySet<PlanFeature> Features);

/// <summary>Server-side plan catalog. Prices are placeholders configured by the platform owner.</summary>
public static class PlanCatalog
{
    private static readonly PlanFeature[] Basic = [PlanFeature.Debts, PlanFeature.Pos, PlanFeature.Telegram, PlanFeature.Offline, PlanFeature.Export];

    public static readonly IReadOnlyDictionary<PlanCode, PlanDefinition> Plans = new Dictionary<PlanCode, PlanDefinition>
    {
        [PlanCode.Free] = new(PlanCode.Free, 0m, 1, 1, 200, Basic.ToHashSet()),
        [PlanCode.Pro] = new(PlanCode.Pro, 99m, 3, 1, null, Basic.Concat([PlanFeature.Inventory, PlanFeature.Suppliers, PlanFeature.AdvancedReports, PlanFeature.Assistant, PlanFeature.Import]).ToHashSet()),
        [PlanCode.Business] = new(PlanCode.Business, 249m, null, null, null, Enum.GetValues<PlanFeature>().ToHashSet()),
        [PlanCode.Pilot] = new(PlanCode.Pilot, 0m, null, null, null, Enum.GetValues<PlanFeature>().ToHashSet()),
    };

    public static PlanDefinition Get(PlanCode code) => Plans[code];
}

public enum SubscriptionStatus
{
    Active = 1,
    PastDue = 2,
    Cancelled = 3,
}

public sealed class Subscription : Entity, ITenantEntity
{
    private Subscription() { }

    public Subscription(Guid shopId, PlanCode plan, DateTimeOffset now, DateTimeOffset? periodEnd)
    {
        ShopId = shopId;
        Plan = plan;
        StartedAt = now;
        CurrentPeriodEnd = periodEnd;
    }

    public Guid ShopId { get; private set; }
    public PlanCode Plan { get; private set; }
    public SubscriptionStatus Status { get; private set; } = SubscriptionStatus.Active;
    public DateTimeOffset StartedAt { get; private set; }
    public DateTimeOffset? CurrentPeriodEnd { get; private set; }

    /// <summary>Effective plan: past-due subscriptions after period end fall back to Free (data is never deleted).</summary>
    public PlanCode EffectivePlan(DateTimeOffset now) =>
        Status == SubscriptionStatus.Active && (CurrentPeriodEnd is null || CurrentPeriodEnd > now) ? Plan : PlanCode.Free;

    public void ChangePlan(PlanCode plan, DateTimeOffset? periodEnd)
    {
        Plan = plan;
        CurrentPeriodEnd = periodEnd;
        Status = SubscriptionStatus.Active;
    }

    public void ExtendTo(DateTimeOffset periodEnd)
    {
        CurrentPeriodEnd = periodEnd;
        Status = SubscriptionStatus.Active;
    }

    public void MarkPastDue() => Status = SubscriptionStatus.PastDue;
}

public enum InvoiceStatus
{
    Pending = 1,
    Paid = 2,
    Cancelled = 3,
}

public sealed class Invoice : Entity, ITenantEntity
{
    private Invoice() { }

    public Invoice(Guid shopId, string number, PlanCode plan, decimal amount, DateOnly periodStart, DateOnly periodEnd, DateTimeOffset now)
    {
        ShopId = shopId;
        Number = number;
        Plan = plan;
        Amount = Money.EnsureNonNegative(amount);
        PeriodStart = periodStart;
        PeriodEnd = periodEnd;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public string Number { get; private set; } = string.Empty;
    public PlanCode Plan { get; private set; }
    public decimal Amount { get; private set; }
    public DateOnly PeriodStart { get; private set; }
    public DateOnly PeriodEnd { get; private set; }
    public InvoiceStatus Status { get; private set; } = InvoiceStatus.Pending;
    public string Provider { get; private set; } = "manual";
    public string? ExternalReference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? PaidAt { get; private set; }

    public void MarkPaid(string? externalReference, DateTimeOffset now)
    {
        if (Status != InvoiceStatus.Pending)
        {
            throw DomainException.Conflict(ErrorCodes.ValidationFailed);
        }

        Status = InvoiceStatus.Paid;
        ExternalReference = Guard.Optional(externalReference, 100);
        PaidAt = now;
    }

    public void Cancel()
    {
        if (Status != InvoiceStatus.Pending)
        {
            throw DomainException.Conflict(ErrorCodes.ValidationFailed);
        }

        Status = InvoiceStatus.Cancelled;
    }
}

public enum SyncStatus
{
    Pending = 1,
    Syncing = 2,
    Synced = 3,
    Conflict = 4,
    Failed = 5,
}

/// <summary>Server-side record of an offline command (idempotent by device+client id).</summary>
public sealed class SyncCommand : Entity, ITenantEntity
{
    private SyncCommand() { }

    public SyncCommand(Guid shopId, Guid userId, string deviceId, Guid clientCommandId, string type, DateTimeOffset clientCreatedAt, DateTimeOffset now)
    {
        ShopId = shopId;
        UserId = userId;
        DeviceId = Guard.Required(deviceId, ErrorCodes.ValidationFailed, 100);
        ClientCommandId = clientCommandId;
        Type = type;
        ClientCreatedAt = clientCreatedAt;
        ReceivedAt = now;
        Status = SyncStatus.Syncing;
    }

    public Guid ShopId { get; private set; }
    public Guid UserId { get; private set; }
    public string DeviceId { get; private set; } = string.Empty;
    public Guid ClientCommandId { get; private set; }
    public string Type { get; private set; } = string.Empty;
    public SyncStatus Status { get; private set; }
    public string? ErrorCode { get; private set; }
    public Guid? ResultEntityId { get; private set; }
    public DateTimeOffset ClientCreatedAt { get; private set; }
    public DateTimeOffset ReceivedAt { get; private set; }
    public DateTimeOffset? ProcessedAt { get; private set; }

    public void Complete(SyncStatus status, Guid? resultEntityId, string? errorCode, DateTimeOffset now)
    {
        Status = status;
        ResultEntityId = resultEntityId;
        ErrorCode = errorCode;
        ProcessedAt = now;
    }
}

/// <summary>Assistant query log: only the intent and period are stored, never raw business data.</summary>
public sealed class AssistantQuery : Entity, ITenantEntity
{
    private AssistantQuery() { }

    public AssistantQuery(Guid shopId, Guid userId, string intent, DateOnly? periodFrom, DateOnly? periodTo, bool answered, DateTimeOffset now)
    {
        ShopId = shopId;
        UserId = userId;
        Intent = intent;
        PeriodFrom = periodFrom;
        PeriodTo = periodTo;
        Answered = answered;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid UserId { get; private set; }
    public string Intent { get; private set; } = string.Empty;
    public DateOnly? PeriodFrom { get; private set; }
    public DateOnly? PeriodTo { get; private set; }
    public bool Answered { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}
