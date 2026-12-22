namespace HisobNavo.Contracts.Platform;

public sealed record NotificationDto(Guid Id, Guid? CustomerId, string? CustomerName, string Type, string Status, int Attempts, string? LastError, DateTimeOffset CreatedAt, DateTimeOffset? SentAt);

public sealed record AssistantAskRequest(string Question, string? Language);

/// <summary>Answer with explicit period, formula and data source. Never invents numbers.</summary>
public sealed record AssistantAnswerDto(
    string Intent,
    string Text,
    DateOnly? PeriodFrom,
    DateOnly? PeriodTo,
    string? Formula,
    IReadOnlyList<AssistantRow> Rows,
    bool InsufficientData,
    IReadOnlyList<string> Suggestions,
    AssistantAction? ProposedAction);

public sealed record AssistantRow(string Label, decimal Value, string? Unit);

public sealed record AssistantAction(string Kind, Guid? SupplierId, IReadOnlyList<AssistantActionLine> Lines);

public sealed record AssistantActionLine(Guid ProductId, string ProductName, decimal Quantity, decimal UnitCost);

public sealed record ConfirmPurchaseDraftRequest(Guid SupplierId, Guid WarehouseId, IReadOnlyList<AssistantActionLine> Lines);

public sealed record PlanDto(string Code, decimal MonthlyPrice, int? MaxSellers, int? MaxBranches, int? MaxProducts, IReadOnlyList<string> Features);

public sealed record BillingDto(string CurrentPlan, string EffectivePlan, string Status, DateTimeOffset? CurrentPeriodEnd, IReadOnlyList<PlanDto> Plans, IReadOnlyList<InvoiceDto> Invoices, int SellersUsed, int BranchesUsed, int ProductsUsed);

public sealed record InvoiceDto(Guid Id, string Number, string Plan, decimal Amount, DateOnly PeriodStart, DateOnly PeriodEnd, string Status, DateTimeOffset CreatedAt, DateTimeOffset? PaidAt);

public sealed record RequestPlanRequest(string Plan, int Months);

public sealed record MarkInvoicePaidRequest(string? ExternalReference);

public sealed record SyncCommandDto(Guid ClientCommandId, string Type, DateTimeOffset ClientCreatedAt, string Payload);

public sealed record SyncBatchRequest(string DeviceId, IReadOnlyList<SyncCommandDto> Commands);

public sealed record SyncResultItem(Guid ClientCommandId, string Status, Guid? EntityId, string? ErrorCode);

public sealed record SyncBatchResponse(IReadOnlyList<SyncResultItem> Results, DateTimeOffset ServerTime);

public sealed record ImportResultDto(int Total, int Created, int Updated, int Skipped, IReadOnlyList<ImportErrorDto> Errors);

public sealed record ImportErrorDto(int Row, string Code, string? Column);

public static class SyncCommandTypes
{
    public const string CreateOperation = "operation.create";
    public const string CreateSale = "sale.create";
    public const string CreateCustomer = "customer.create";
    public const string CreateExpense = "expense.create";
}

public sealed record CreateSupportTicketRequest(string Subject, string Message);

public sealed record SupportReplyRequest(string Reply);

/// <summary>Support ticket. ShopName is filled only for platform-admin listings.</summary>
public sealed record SupportTicketDto(
    Guid Id,
    string Subject,
    string Message,
    string Status,
    string? Reply,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RepliedAt,
    string? ShopName);
