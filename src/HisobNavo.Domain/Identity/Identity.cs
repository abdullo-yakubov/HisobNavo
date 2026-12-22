using HisobNavo.Domain.Common;
using HisobNavo.Domain.Shops;

namespace HisobNavo.Domain.Identity;

public enum ShopRole
{
    Owner = 1,
    Manager = 2,
    Seller = 3,
    Stockkeeper = 4,
    Accountant = 5,
}

/// <summary>Fine-grained server-side permissions. UI hiding is never access control.</summary>
public enum Permission
{
    CustomersView,
    CustomersManage,
    OperationsCreate,
    OperationsReverseOwn,
    OperationsReverseAny,
    ReportsToday,
    ReportsFull,
    ReportsExport,
    MembersManage,
    SettingsManage,
    SalesCreate,
    SalesDiscount,
    SalesReturn,
    ShiftOperate,
    ShiftsViewAll,
    ProductsView,
    ProductsManage,
    StockView,
    StockManage,
    StockNegativeOverride,
    SuppliersView,
    SuppliersManage,
    PurchasesManage,
    SupplierPayments,
    ExpensesView,
    ExpensesManage,
    AccountsManage,
    BranchesManage,
    AssistantUse,
    BillingManage,
    ImportData,
    AuditView,
}

public static class RolePermissions
{
    private static readonly IReadOnlyDictionary<ShopRole, IReadOnlySet<Permission>> Map = new Dictionary<ShopRole, IReadOnlySet<Permission>>
    {
        [ShopRole.Owner] = Enum.GetValues<Permission>().ToHashSet(),
        [ShopRole.Manager] = Enum.GetValues<Permission>()
            .Except([Permission.MembersManage, Permission.SettingsManage, Permission.BillingManage, Permission.BranchesManage])
            .ToHashSet(),
        [ShopRole.Seller] = new HashSet<Permission>
        {
            Permission.CustomersView, Permission.CustomersManage, Permission.OperationsCreate, Permission.OperationsReverseOwn,
            Permission.ReportsToday, Permission.SalesCreate, Permission.SalesReturn, Permission.ShiftOperate,
            Permission.ProductsView, Permission.StockView,
        },
        [ShopRole.Stockkeeper] = new HashSet<Permission>
        {
            Permission.ProductsView, Permission.ProductsManage, Permission.StockView, Permission.StockManage,
            Permission.SuppliersView, Permission.PurchasesManage,
        },
        [ShopRole.Accountant] = new HashSet<Permission>
        {
            Permission.CustomersView, Permission.ReportsToday, Permission.ReportsFull, Permission.ReportsExport,
            Permission.ProductsView, Permission.StockView, Permission.SuppliersView, Permission.ExpensesView,
            Permission.ShiftsViewAll, Permission.AuditView,
        },
    };

    public static IReadOnlySet<Permission> For(ShopRole role) => Map[role];

    public static bool Has(ShopRole role, Permission permission) => Map[role].Contains(permission);
}

public sealed class User : Entity
{
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private User() { }

    public User(string phone, string fullName, string language, DateTimeOffset now)
    {
        Phone = Common.Phone.Normalize(phone);
        FullName = Guard.Required(fullName);
        Language = Languages.Normalize(language);
        CreatedAt = now;
    }

    public string Phone { get; private set; } = string.Empty;
    public string PasswordHash { get; private set; } = string.Empty;
    public string FullName { get; private set; } = string.Empty;
    public string Language { get; private set; } = Languages.Tajik;
    public bool IsBlocked { get; private set; }
    public bool IsPlatformAdmin { get; private set; }
    public int FailedLoginCount { get; private set; }
    public DateTimeOffset? FailedWindowStartedAt { get; private set; }
    public DateTimeOffset? LockoutUntil { get; private set; }
    public DateTimeOffset? LastLoginAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void SetPasswordHash(string hash) => PasswordHash = hash;

    public void SetLanguage(string language) => Language = Languages.Normalize(language);

    public void Block() => IsBlocked = true;

    public void Unblock() => IsBlocked = false;

    public void GrantPlatformAdmin() => IsPlatformAdmin = true;

    public bool IsLockedOut(DateTimeOffset now) => LockoutUntil is not null && LockoutUntil > now;

    /// <summary>5 wrong passwords within 15 minutes lock the account for 15 minutes.</summary>
    public void RegisterFailedLogin(DateTimeOffset now)
    {
        if (FailedWindowStartedAt is null || now - FailedWindowStartedAt > LockoutDuration)
        {
            FailedWindowStartedAt = now;
            FailedLoginCount = 0;
        }

        FailedLoginCount++;
        if (FailedLoginCount >= MaxFailedLogins)
        {
            LockoutUntil = now + LockoutDuration;
            FailedLoginCount = 0;
            FailedWindowStartedAt = null;
        }
    }

    public void RegisterSuccessfulLogin(DateTimeOffset now)
    {
        FailedLoginCount = 0;
        FailedWindowStartedAt = null;
        LockoutUntil = null;
        LastLoginAt = now;
    }
}

public sealed class ShopMember : ITenantEntity
{
    private ShopMember() { }

    public ShopMember(Guid shopId, Guid userId, ShopRole role, DateTimeOffset now)
    {
        ShopId = shopId;
        UserId = userId;
        Role = role;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid UserId { get; private set; }
    public ShopRole Role { get; private set; }
    public bool IsActive { get; private set; } = true;

    /// <summary>Allowed branches; empty means all branches of the shop.</summary>
    public List<Guid> BranchIds { get; private set; } = [];

    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? LastSeenAt { get; private set; }

    public bool CanAccessBranch(Guid branchId) => Role == ShopRole.Owner || BranchIds.Count == 0 || BranchIds.Contains(branchId);

    public void Change(ShopRole role, bool isActive, IEnumerable<Guid> branchIds)
    {
        if (Role == ShopRole.Owner || role == ShopRole.Owner)
        {
            throw new DomainException(ErrorCodes.CannotChangeOwner);
        }

        Role = role;
        IsActive = isActive;
        BranchIds = branchIds.Distinct().ToList();
    }

    public void Touch(DateTimeOffset now) => LastSeenAt = now;
}

/// <summary>Refresh token stored only as a hash. Rotation: each use revokes the token; reuse revokes the family.</summary>
public sealed class RefreshToken : Entity
{
    private RefreshToken() { }

    public RefreshToken(Guid userId, Guid shopId, string tokenHash, Guid familyId, DateTimeOffset now, TimeSpan lifetime)
    {
        UserId = userId;
        ShopId = shopId;
        TokenHash = tokenHash;
        FamilyId = familyId;
        CreatedAt = now;
        ExpiresAt = now + lifetime;
    }

    public Guid UserId { get; private set; }
    public Guid ShopId { get; private set; }
    public string TokenHash { get; private set; } = string.Empty;
    public Guid FamilyId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }
    public DateTimeOffset? RevokedAt { get; private set; }
    public Guid? ReplacedById { get; private set; }

    public bool IsActive(DateTimeOffset now) => RevokedAt is null && ExpiresAt > now;

    public void Revoke(DateTimeOffset now, Guid? replacedBy = null)
    {
        RevokedAt ??= now;
        ReplacedById = replacedBy ?? ReplacedById;
    }
}
