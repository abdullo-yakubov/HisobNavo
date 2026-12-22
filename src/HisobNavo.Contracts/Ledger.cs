namespace HisobNavo.Contracts.Ledger;

public sealed record CustomerListItem(Guid Id, string Name, string? Phone, decimal Balance, decimal? DebtLimit, DateTimeOffset? LastOperationAt, int? DebtDays, bool TelegramLinked, bool IsArchived);

public sealed record CustomerDto(
    Guid Id,
    string Name,
    string? Phone,
    decimal Balance,
    decimal? DebtLimit,
    decimal? EffectiveLimit,
    string? Note,
    DateTimeOffset? LastOperationAt,
    DateTimeOffset? DebtSince,
    DateTimeOffset? LastReminderAt,
    bool NotificationsConsent,
    string Language,
    bool TelegramLinked,
    bool IsArchived,
    DateTimeOffset CreatedAt);

/// <summary>Explainable credit score (0–100) and grade New|A|B|C|D; Reasons are localizable codes.</summary>
public sealed record CustomerCreditDto(
    int Score,
    string Grade,
    decimal? RecommendedLimit,
    decimal? CurrentLimit,
    decimal TotalBorrowed,
    decimal TotalRepaid,
    double? AverageDaysToRepay,
    int OldestOpenDebtDays,
    int? DaysSinceLastRepayment,
    decimal PeakBalance,
    IReadOnlyList<string> Reasons);

public sealed record SaveCustomerRequest(string Name, string? Phone, decimal? DebtLimit, string? Note, bool NotificationsConsent, string? Language, decimal? OpeningBalance);

/// <summary>Kind: DebtIssue | DebtRepayment | OpeningBalance.</summary>
public sealed record CreateOperationRequest(
    Guid CustomerId,
    string Kind,
    decimal Amount,
    Guid? PaymentMethodId,
    decimal? ManualNetAmount,
    string? Comment,
    bool ConfirmLimit,
    bool ConfirmOverpayment);

public sealed record ReverseOperationRequest(string Reason);

public sealed record OperationDto(
    Guid Id,
    string Type,
    Guid? CustomerId,
    string? CustomerName,
    Guid? SupplierId,
    string? SupplierName,
    decimal Amount,
    decimal DebtDelta,
    decimal SupplierDebtDelta,
    decimal CashDelta,
    Guid? MoneyAccountId,
    Guid? PaymentMethodId,
    string? PaymentMethodName,
    decimal GrossAmount,
    decimal DeductionAmount,
    decimal NetAmount,
    decimal DeductionRate,
    string? DeductionKind,
    bool NetEditedManually,
    Guid? ReversedOperationId,
    Guid? ReversedById,
    string? ReversalReason,
    Guid? SaleId,
    Guid? ExpenseCategoryId,
    string? Comment,
    bool LimitOverride,
    Guid CreatedBy,
    string? CreatedByName,
    DateTimeOffset CreatedAt,
    decimal? BalanceAfter,
    bool CanReverse);

public sealed record CreateOperationResponse(OperationDto Operation, decimal CustomerBalance, bool Replayed);

public sealed record CashMovementRequest(bool IsIn, Guid MoneyAccountId, decimal Amount, string Reason);

public sealed record TransferRequest(Guid FromAccountId, Guid ToAccountId, decimal Amount, string? Comment);

public sealed record ExpenseRequest(Guid ExpenseCategoryId, Guid MoneyAccountId, decimal Amount, string? Comment);

public sealed record OperationFilter(DateOnly? From, DateOnly? To, string? Type, Guid? CustomerId, Guid? SupplierId, Guid? MoneyAccountId, Guid? CreatedBy, int Page = 1, int PageSize = 50);

public sealed record TelegramInviteResponse(string Code, string DeepLink, DateTimeOffset ExpiresAt);

public sealed record SupplierDto(Guid Id, string Name, string? Phone, int? PaymentTermDays, string? Note, decimal Balance, DateTimeOffset? LastOperationAt, bool IsArchived);

public sealed record SaveSupplierRequest(string Name, string? Phone, int? PaymentTermDays, string? Note);

public sealed record SupplierPaymentRequest(Guid MoneyAccountId, decimal Amount, string? Comment);
