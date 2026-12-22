namespace HisobNavo.Domain.Common;

/// <summary>Base entity with a time-ordered UUID v7 identifier.</summary>
public abstract class Entity
{
    public Guid Id { get; protected set; } = Guid.CreateVersion7();
}

/// <summary>Marks an entity that belongs to exactly one shop (tenant).</summary>
public interface ITenantEntity
{
    Guid ShopId { get; }
}

public enum DomainErrorKind
{
    Validation,
    NotFound,
    Conflict,
    NeedsConfirmation,
    Forbidden,
    PlanLimit,
    TooManyRequests,
    Unauthorized,
}

/// <summary>Business rule violation with a stable machine-readable code (never free text for clients).</summary>
public sealed class DomainException : Exception
{
    public DomainException(string code, DomainErrorKind kind = DomainErrorKind.Validation, IReadOnlyDictionary<string, object?>? details = null)
        : base(code)
    {
        Code = code;
        Kind = kind;
        Details = details;
    }

    public string Code { get; }
    public DomainErrorKind Kind { get; }
    public IReadOnlyDictionary<string, object?>? Details { get; }

    public static DomainException NotFound(string code) => new(code, DomainErrorKind.NotFound);
    public static DomainException Conflict(string code) => new(code, DomainErrorKind.Conflict);
    public static DomainException Forbidden(string code = ErrorCodes.Forbidden) => new(code, DomainErrorKind.Forbidden);
    public static DomainException Confirm(string code, IReadOnlyDictionary<string, object?>? details = null) => new(code, DomainErrorKind.NeedsConfirmation, details);
}

public static class ErrorCodes
{
    public const string Forbidden = "forbidden";
    public const string ValidationFailed = "validation_failed";
    public const string AmountInvalid = "amount_invalid";
    public const string QuantityInvalid = "quantity_invalid";
    public const string NameRequired = "name_required";
    public const string PhoneInvalid = "phone_invalid";
    public const string PhoneTaken = "phone_taken";
    public const string PasswordTooShort = "password_too_short";
    public const string PasswordTooWeak = "password_too_weak";
    public const string InvalidCredentials = "invalid_credentials";
    public const string AccountLocked = "account_locked";
    public const string UserBlocked = "user_blocked";
    public const string RefreshTokenInvalid = "refresh_token_invalid";
    public const string ShopNotFound = "shop_not_found";
    public const string MemberNotFound = "member_not_found";
    public const string CannotChangeOwner = "cannot_change_owner";
    public const string CustomerNotFound = "customer_not_found";
    public const string CustomerRequired = "customer_required";
    public const string CustomerArchived = "customer_archived";
    public const string CustomerBalanceNotZero = "customer_balance_not_zero";
    public const string CustomerPhoneDuplicate = "customer_phone_duplicate";
    public const string OverpaymentNeedsConfirm = "overpayment_needs_confirm";
    public const string LimitExceededNeedsConfirm = "limit_exceeded_needs_confirm";
    public const string OperationNotFound = "operation_not_found";
    public const string AlreadyReversed = "already_reversed";
    public const string CannotReverseReversal = "cannot_reverse_reversal";
    public const string ReversalWindowExpired = "reversal_window_expired";
    public const string ReversalNotOwn = "reversal_not_own";
    public const string ReasonRequired = "reason_required";
    public const string ReverseViaDocument = "reverse_via_document";
    public const string PaymentMethodRequired = "payment_method_required";
    public const string PaymentMethodNotFound = "payment_method_not_found";
    public const string NetAmountInvalid = "net_amount_invalid";
    public const string RateInvalid = "rate_invalid";
    public const string IdempotencyKeyRequired = "idempotency_key_required";
    public const string IdempotencyKeyReused = "idempotency_key_reused";
    public const string ReminderTooSoon = "reminder_too_soon";
    public const string TelegramNotLinked = "telegram_not_linked";
    public const string TelegramInviteNotFound = "telegram_invite_not_found";
    public const string NotificationsDisabled = "notifications_disabled";
    public const string ProductNotFound = "product_not_found";
    public const string BarcodeDuplicate = "barcode_duplicate";
    public const string SkuDuplicate = "sku_duplicate";
    public const string CategoryNotFound = "category_not_found";
    public const string WarehouseNotFound = "warehouse_not_found";
    public const string InsufficientStock = "insufficient_stock";
    public const string StockDocumentEmpty = "stock_document_empty";
    public const string SameWarehouse = "same_warehouse";
    public const string TransferNotPending = "transfer_not_pending";
    public const string SupplierNotFound = "supplier_not_found";
    public const string SupplierBalanceNotZero = "supplier_balance_not_zero";
    public const string PurchaseOrderNotFound = "purchase_order_not_found";
    public const string PurchaseOrderStateInvalid = "purchase_order_state_invalid";
    public const string ReceiveExceedsOrder = "receive_exceeds_order";
    public const string SaleNotFound = "sale_not_found";
    public const string SaleEmpty = "sale_empty";
    public const string PaymentsMismatch = "payments_mismatch";
    public const string DiscountNotAllowed = "discount_not_allowed";
    public const string DiscountInvalid = "discount_invalid";
    public const string ReturnExceedsSold = "return_exceeds_sold";
    public const string ShiftRequired = "shift_required";
    public const string ShiftAlreadyOpen = "shift_already_open";
    public const string ShiftNotFound = "shift_not_found";
    public const string ShiftClosed = "shift_closed";
    public const string DiscrepancyCommentRequired = "discrepancy_comment_required";
    public const string AccountNotFound = "account_not_found";
    public const string SameAccount = "same_account";
    public const string NotificationNotFound = "notification_not_found";
    public const string CashAccountRequired = "cash_account_required";
    public const string ExpenseCategoryNotFound = "expense_category_not_found";
    public const string BranchNotFound = "branch_not_found";
    public const string BranchAccessDenied = "branch_access_denied";
    public const string PlanFeatureUnavailable = "plan_feature_unavailable";
    public const string PlanLimitReached = "plan_limit_reached";
    public const string AssistantDisabled = "assistant_disabled";
    public const string ImportInvalid = "import_invalid";
    public const string SyncCommandUnknown = "sync_command_unknown";
    public const string InvoiceNotFound = "invoice_not_found";
    public const string RateLimited = "rate_limited";
    public const string PhotoInvalid = "photo_invalid";
    public const string PhotoNotFound = "photo_not_found";
    public const string SupportTicketNotFound = "support_ticket_not_found";
    public const string SupportTicketClosed = "support_ticket_closed";
    public const string SupportSubjectRequired = "support_subject_required";
    public const string SupportMessageRequired = "support_message_required";
    public const string ApiKeyNotFound = "api_key_not_found";
    public const string ApiKeyRevoked = "api_key_revoked";
    public const string ApiKeyLimitReached = "api_key_limit_reached";
    public const string ApiKeyInvalid = "api_key_invalid";
}

/// <summary>Money rules: TJS with two decimal places (dirams). Never use floating point.</summary>
public static class Money
{
    public const decimal MaxAmount = 1_000_000m;

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>Validates a positive amount with at most two decimals and not above the limit.</summary>
    public static decimal EnsureValid(decimal amount)
    {
        if (amount <= 0 || amount > MaxAmount || Round(amount) != amount)
        {
            throw new DomainException(ErrorCodes.AmountInvalid);
        }

        return amount;
    }

    public static decimal EnsureNonNegative(decimal amount)
    {
        if (amount < 0 || amount > MaxAmount * 100 || Round(amount) != amount)
        {
            throw new DomainException(ErrorCodes.AmountInvalid);
        }

        return amount;
    }
}

/// <summary>Stock quantities allow three decimals (kg, liters).</summary>
public static class Quantity
{
    public const decimal MaxQuantity = 1_000_000m;

    public static decimal Round(decimal value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    public static decimal EnsurePositive(decimal qty)
    {
        if (qty <= 0 || qty > MaxQuantity || Round(qty) != qty)
        {
            throw new DomainException(ErrorCodes.QuantityInvalid);
        }

        return qty;
    }
}

public static class Guard
{
    public static string Required(string? value, string code = ErrorCodes.NameRequired, int maxLength = 200)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > maxLength)
        {
            throw new DomainException(code);
        }

        return trimmed;
    }

    public static string? Optional(string? value, int maxLength = 500)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Length > maxLength)
        {
            throw new DomainException(ErrorCodes.ValidationFailed);
        }

        return trimmed;
    }

    public static string Reason(string? reason) => Required(reason, ErrorCodes.ReasonRequired, 500);
}

/// <summary>Normalizes phone numbers to E.164-like digits with leading '+'. Tajik local 9-digit numbers get +992.</summary>
public static class Phone
{
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new DomainException(ErrorCodes.PhoneInvalid);
        }

        var digits = new string(raw.Where(char.IsDigit).ToArray());
        if (digits.Length == 9)
        {
            digits = "992" + digits;
        }

        if (digits.Length is < 10 or > 15)
        {
            throw new DomainException(ErrorCodes.PhoneInvalid);
        }

        return "+" + digits;
    }

    public static string? NormalizeOptional(string? raw) => string.IsNullOrWhiteSpace(raw) ? null : Normalize(raw);

    /// <summary>Masks a phone for logs: +992*****4567.</summary>
    public static string Mask(string? phone) =>
        string.IsNullOrEmpty(phone) || phone.Length < 5 ? "***" : phone[..4] + new string('*', phone.Length - 8 > 0 ? phone.Length - 8 : 1) + phone[^4..];
}

/// <summary>Business time zone helpers: store UTC, report "today"/"month" by Asia/Dushanbe.</summary>
public static class BusinessClock
{
    public const string DefaultTimeZoneId = "Asia/Dushanbe";

    public static TimeZoneInfo Resolve(string? id)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id ?? DefaultTimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            // Dushanbe is UTC+5 without DST.
            return TimeZoneInfo.CreateCustomTimeZone(DefaultTimeZoneId, TimeSpan.FromHours(5), DefaultTimeZoneId, DefaultTimeZoneId);
        }
    }

    public static DateOnly LocalDate(DateTimeOffset utc, TimeZoneInfo tz) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, tz).DateTime);

    /// <summary>Converts a local date range [from, to] (inclusive) into a UTC half-open interval.</summary>
    public static (DateTimeOffset FromUtc, DateTimeOffset ToUtc) ToUtcRange(DateOnly from, DateOnly to, TimeZoneInfo tz)
    {
        var start = from.ToDateTime(TimeOnly.MinValue);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var startOffset = tz.GetUtcOffset(start);
        var endOffset = tz.GetUtcOffset(end);
        return (new DateTimeOffset(start, startOffset).ToUniversalTime(), new DateTimeOffset(end, endOffset).ToUniversalTime());
    }
}
