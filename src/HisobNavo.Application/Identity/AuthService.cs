using System.Security.Cryptography;
using System.Text;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts.Auth;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Identity;

public sealed class AuthService(
    IAppDbContext db,
    IPasswordHasher<User> hasher,
    ITokenService tokens,
    IClock clock,
    IAuditWriter audit,
    ICurrentUser current,
    IFeatureGate features)
{
    public const int MinPasswordLength = 8;
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);

    /// <summary>Creates a shop with sensible defaults (main branch, warehouse, cash/bank accounts, payment methods) and its owner.</summary>
    public async Task<TokenResponse> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        ValidatePassword(request.Password);
        var now = clock.UtcNow;
        var phone = Phone.Normalize(request.Phone);
        if (await db.Users.AnyAsync(u => u.Phone == phone, ct))
        {
            throw DomainException.Conflict(ErrorCodes.PhoneTaken);
        }

        var shop = new Shop(request.ShopName, request.ShopAddress, request.Language, now);
        var user = new User(phone, request.FullName, request.Language, now);
        user.SetPasswordHash(hasher.HashPassword(user, request.Password));
        var member = new ShopMember(shop.Id, user.Id, ShopRole.Owner, now);

        db.Shops.Add(shop);
        db.Users.Add(user);
        db.ShopMembers.Add(member);
        ShopDefaults.Seed(db, shop, now);
        audit.Write(AuditActions.ShopCreated, nameof(Shop), shop.Id, new { shop.Name }, shop.Id);

        var result = IssueTokens(user, member, Guid.CreateVersion7(), now);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (db.IsUniqueViolation(ex))
        {
            throw DomainException.Conflict(ErrorCodes.PhoneTaken);
        }

        return result;
    }

    public async Task<TokenResponse> LoginAsync(LoginRequest request, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var phone = Phone.NormalizeOptional(request.Phone) ?? string.Empty;
        var user = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
        if (user is null)
        {
            // Equalize timing to avoid user enumeration.
            hasher.HashPassword(new User("+992000000000", "x", Languages.Tajik, now), request.Password ?? string.Empty);
            throw new DomainException(ErrorCodes.InvalidCredentials, DomainErrorKind.Unauthorized);
        }

        if (user.IsLockedOut(now))
        {
            throw new DomainException(ErrorCodes.AccountLocked, DomainErrorKind.TooManyRequests);
        }

        var verify = hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password ?? string.Empty);
        if (verify == PasswordVerificationResult.Failed)
        {
            user.RegisterFailedLogin(now);
            audit.Write(AuditActions.LoginFailed, nameof(User), user.Id);
            await db.SaveChangesAsync(ct);
            throw new DomainException(ErrorCodes.InvalidCredentials, DomainErrorKind.Unauthorized);
        }

        if (user.IsBlocked)
        {
            throw DomainException.Forbidden(ErrorCodes.UserBlocked);
        }

        if (verify == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.SetPasswordHash(hasher.HashPassword(user, request.Password!));
        }

        var members = await db.ShopMembers.IgnoreQueryFilters()
            .Where(m => m.UserId == user.Id && m.IsActive)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
        var member = (request.ShopId is { } shopId ? members.FirstOrDefault(m => m.ShopId == shopId) : members.FirstOrDefault())
            ?? throw DomainException.Forbidden(ErrorCodes.MemberNotFound);

        user.RegisterSuccessfulLogin(now);
        member.Touch(now);
        audit.Write(AuditActions.Login, nameof(User), user.Id, null, member.ShopId);
        var result = IssueTokens(user, member, Guid.CreateVersion7(), now);
        await db.SaveChangesAsync(ct);
        return result;
    }

    /// <summary>Rotates the refresh token. Reuse of a revoked token revokes the whole family (token theft detection).</summary>
    public async Task<TokenResponse> RefreshAsync(RefreshRequest request, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var hash = HashToken(request.RefreshToken);
        var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct)
            ?? throw new DomainException(ErrorCodes.RefreshTokenInvalid, DomainErrorKind.Unauthorized);

        if (token.RevokedAt is not null)
        {
            var family = await db.RefreshTokens.Where(t => t.FamilyId == token.FamilyId && t.RevokedAt == null).ToListAsync(ct);
            family.ForEach(t => t.Revoke(now));
            await db.SaveChangesAsync(ct);
            throw new DomainException(ErrorCodes.RefreshTokenInvalid, DomainErrorKind.Unauthorized);
        }

        if (!token.IsActive(now))
        {
            throw new DomainException(ErrorCodes.RefreshTokenInvalid, DomainErrorKind.Unauthorized);
        }

        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == token.UserId, ct);
        var member = await db.ShopMembers.IgnoreQueryFilters()
            .FirstOrDefaultAsync(m => m.UserId == token.UserId && m.ShopId == token.ShopId && m.IsActive, ct);
        if (user is null || user.IsBlocked || member is null)
        {
            token.Revoke(now);
            await db.SaveChangesAsync(ct);
            throw new DomainException(ErrorCodes.RefreshTokenInvalid, DomainErrorKind.Unauthorized);
        }

        member.Touch(now);
        var (result, created) = IssueTokensWithEntity(user, member, token.FamilyId, now);
        token.Revoke(now, created.Id);
        await db.SaveChangesAsync(ct);
        return result;
    }

    public async Task LogoutAsync(LogoutRequest request, CancellationToken ct)
    {
        var hash = HashToken(request.RefreshToken);
        var token = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash && t.UserId == current.UserId, ct);
        if (token is not null)
        {
            token.Revoke(clock.UtcNow);
            await db.SaveChangesAsync(ct);
        }
    }

    public async Task ChangePasswordAsync(ChangePasswordRequest request, CancellationToken ct)
    {
        ValidatePassword(request.NewPassword);
        var user = await db.Users.FirstAsync(u => u.Id == current.UserId, ct);
        if (hasher.VerifyHashedPassword(user, user.PasswordHash, request.CurrentPassword ?? string.Empty) == PasswordVerificationResult.Failed)
        {
            throw new DomainException(ErrorCodes.InvalidCredentials);
        }

        user.SetPasswordHash(hasher.HashPassword(user, request.NewPassword));
        var now = clock.UtcNow;
        var active = await db.RefreshTokens.Where(t => t.UserId == user.Id && t.RevokedAt == null).ToListAsync(ct);
        active.ForEach(t => t.Revoke(now));
        await db.SaveChangesAsync(ct);
    }

    public async Task<MeResponse> MeAsync(CancellationToken ct)
    {
        var user = await db.Users.FirstAsync(u => u.Id == current.UserId, ct);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var plan = await features.GetEffectivePlanAsync(shop.Id, ct);
        var permissions = RolePermissions.For(current.Role).Select(p => p.ToString()).Order().ToList();
        return new MeResponse(
            user.Id, user.FullName, user.Phone, user.Language, shop.Id, shop.Name, current.Role.ToString(), permissions,
            plan.ToString(), PlanCatalog.Get(plan).Features.Select(f => f.ToString()).Order().ToList(),
            current.BranchIds, shop.TimeZoneId, shop.AssistantEnabled, user.IsPlatformAdmin);
    }

    public async Task<IReadOnlyList<ShopChoice>> MyShopsAsync(CancellationToken ct)
    {
        var members = await db.ShopMembers.IgnoreQueryFilters().Where(m => m.UserId == current.UserId && m.IsActive).ToListAsync(ct);
        var ids = members.Select(m => m.ShopId).ToList();
        var shops = await db.Shops.IgnoreQueryFilters().Where(s => ids.Contains(s.Id)).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        return members.Select(m => new ShopChoice(m.ShopId, shops.GetValueOrDefault(m.ShopId, "?"), m.Role.ToString())).ToList();
    }

    public async Task SetLanguageAsync(string language, CancellationToken ct)
    {
        var user = await db.Users.FirstAsync(u => u.Id == current.UserId, ct);
        user.SetLanguage(language);
        await db.SaveChangesAsync(ct);
    }

    public static void ValidatePassword(string? password)
    {
        if (password is null || password.Length < MinPasswordLength || password.Length > 128)
        {
            throw new DomainException(ErrorCodes.PasswordTooShort);
        }
    }

    public static string HashToken(string? token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token ?? string.Empty)));

    private TokenResponse IssueTokens(User user, ShopMember member, Guid familyId, DateTimeOffset now) =>
        IssueTokensWithEntity(user, member, familyId, now).Response;

    private (TokenResponse Response, RefreshToken Entity) IssueTokensWithEntity(User user, ShopMember member, Guid familyId, DateTimeOffset now)
    {
        var (access, expires) = tokens.CreateAccessToken(user, member);
        var raw = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var entity = new RefreshToken(user.Id, member.ShopId, HashToken(raw), familyId, now, RefreshLifetime);
        db.RefreshTokens.Add(entity);
        return (new TokenResponse(access, expires, raw, entity.ExpiresAt), entity);
    }
}

/// <summary>Default directory data for a new shop (Тетрадь продавца: cash register + e-wallet/card methods, standard expense categories).</summary>
public static class ShopDefaults
{
    public static void Seed(IAppDbContext db, Shop shop, DateTimeOffset now)
    {
        var branch = new Branch(shop.Id, shop.Language == Languages.Russian ? "Главный" : "Асосӣ", shop.Address, isMain: true);
        var warehouse = new Warehouse(shop.Id, branch.Id, shop.Language == Languages.Russian ? "Основной склад" : "Анбори асосӣ", isDefault: true);
        var cash = new MoneyAccount(shop.Id, branch.Id, shop.Language == Languages.Russian ? "Касса" : "Хазина", MoneyAccountKind.Cash);
        var bank = new MoneyAccount(shop.Id, branch.Id, shop.Language == Languages.Russian ? "Банк / карта" : "Бонк / корт", MoneyAccountKind.Bank);
        var wallet = new MoneyAccount(shop.Id, branch.Id, shop.Language == Languages.Russian ? "Электронный кошелёк" : "Ҳамёни электронӣ", MoneyAccountKind.Wallet);
        db.Branches.Add(branch);
        db.Warehouses.Add(warehouse);
        db.MoneyAccounts.AddRange(cash, bank, wallet);
        db.PaymentMethods.AddRange(
            new PaymentMethod(shop.Id, PaymentMethodCodes.Cash, shop.Language == Languages.Russian ? "Наличные" : "Нақд", cash.Id, isCash: true, autoDeduction: false, sortOrder: 1),
            new PaymentMethod(shop.Id, PaymentMethodCodes.Card, shop.Language == Languages.Russian ? "Карта" : "Корт", bank.Id, isCash: false, autoDeduction: true, sortOrder: 2),
            new PaymentMethod(shop.Id, PaymentMethodCodes.Wallet, shop.Language == Languages.Russian ? "Электронный кошелёк" : "Ҳамёни электронӣ", wallet.Id, isCash: false, autoDeduction: true, sortOrder: 3),
            new PaymentMethod(shop.Id, PaymentMethodCodes.Qr, "QR", bank.Id, isCash: false, autoDeduction: true, sortOrder: 4));
        var names = shop.Language == Languages.Russian
            ? new[] { "Аренда", "Зарплата", "Транспорт", "Коммунальные", "Хозяйственные", "Прочее" }
            : new[] { "Иҷора", "Музд", "Нақлиёт", "Хизматрасонии коммуналӣ", "Хоҷагӣ", "Дигар" };
        for (var i = 0; i < ExpenseCategoryCodes.Defaults.Length; i++)
        {
            db.ExpenseCategories.Add(new ExpenseCategory(shop.Id, ExpenseCategoryCodes.Defaults[i], names[i]));
        }

        db.Subscriptions.Add(new Subscription(shop.Id, PlanCode.Pilot, now, null));
    }
}
