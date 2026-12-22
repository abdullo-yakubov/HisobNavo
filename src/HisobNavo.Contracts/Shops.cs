namespace HisobNavo.Contracts.Shops;

public sealed record ShopSettingsDto(
    string Name,
    string? Address,
    string Language,
    decimal? DefaultDebtLimit,
    string? ReminderTemplate,
    bool AssistantEnabled,
    bool AllowNegativeStock,
    bool RequireShiftForSales);

public sealed record MemberDto(Guid UserId, string FullName, string Phone, string Role, bool IsActive, IReadOnlyList<Guid> BranchIds, DateTimeOffset? LastSeenAt);

public sealed record InviteMemberRequest(string Phone, string FullName, string Role, string? TemporaryPassword, IReadOnlyList<Guid>? BranchIds);

public sealed record UpdateMemberRequest(string Role, bool IsActive, IReadOnlyList<Guid>? BranchIds);

public sealed record BranchDto(Guid Id, string Name, string? Address, bool IsMain, bool IsActive);

public sealed record SaveBranchRequest(string Name, string? Address, bool IsActive);

public sealed record WarehouseDto(Guid Id, Guid BranchId, string Name, bool IsDefault, bool IsActive);

public sealed record CreateWarehouseRequest(Guid BranchId, string Name);

public sealed record MoneyAccountDto(Guid Id, Guid BranchId, string Name, string Kind, bool IsActive, decimal Balance);

public sealed record SaveMoneyAccountRequest(Guid BranchId, string Name, string Kind, bool IsActive);

public sealed record PaymentMethodDto(Guid Id, string Code, string Name, Guid MoneyAccountId, bool IsCash, bool AutoDeduction, bool IsActive, int SortOrder, decimal CurrentRate, string? CurrentKind);

public sealed record SavePaymentMethodRequest(string Code, string Name, Guid MoneyAccountId, bool IsCash, bool AutoDeduction, bool IsActive, int SortOrder);

public sealed record DeductionRuleDto(Guid Id, Guid PaymentMethodId, string Kind, decimal Rate, DateOnly ValidFrom, string? Note, DateTimeOffset CreatedAt);

public sealed record CreateDeductionRuleRequest(Guid PaymentMethodId, string Kind, decimal Rate, DateOnly ValidFrom, string? Note);

public sealed record ExpenseCategoryDto(Guid Id, string Code, string Name, bool IsActive);

public sealed record SaveExpenseCategoryRequest(string Code, string Name, bool IsActive);

public sealed record OnboardingDto(IReadOnlyList<OnboardingStep> Steps, int CompletedCount);

public sealed record OnboardingStep(string Key, bool Done);

public sealed record AuditEntryDto(Guid Id, Guid? UserId, string? UserName, string Action, string EntityType, Guid? EntityId, string? Data, string? Ip, DateTimeOffset CreatedAt);
