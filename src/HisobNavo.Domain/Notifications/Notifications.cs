using System.Security.Cryptography;
using System.Text;
using HisobNavo.Domain.Common;

namespace HisobNavo.Domain.Notifications;

/// <summary>Link between a customer and a Telegram chat. The invite code is stored only as a SHA-256 hash.</summary>
public sealed class TelegramLink : Entity, ITenantEntity
{
    public static readonly TimeSpan InviteLifetime = TimeSpan.FromHours(24);

    private TelegramLink() { }

    public TelegramLink(Guid shopId, Guid customerId, string inviteCodeHash, DateTimeOffset now)
    {
        ShopId = shopId;
        CustomerId = customerId;
        InviteCodeHash = inviteCodeHash;
        InviteExpiresAt = now + InviteLifetime;
        CreatedAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid CustomerId { get; private set; }
    public string? InviteCodeHash { get; private set; }
    public DateTimeOffset? InviteExpiresAt { get; private set; }
    public long? ChatId { get; private set; }
    public bool PhoneVerified { get; private set; }
    public DateTimeOffset? LinkedAt { get; private set; }
    public DateTimeOffset? StoppedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public bool IsActive => ChatId is not null && PhoneVerified && StoppedAt is null;

    public bool IsInviteValid(DateTimeOffset now) => InviteCodeHash is not null && InviteExpiresAt > now;

    /// <summary>Code accepted; the link becomes active after phone confirmation.</summary>
    public void AttachChat(long chatId)
    {
        ChatId = chatId;
        InviteCodeHash = null;
        InviteExpiresAt = null;
    }

    /// <summary>Phone shared via Telegram contact must match the customer's phone.</summary>
    public bool ConfirmPhone(string? customerPhone, string sharedPhone, DateTimeOffset now)
    {
        if (customerPhone is null || Phone.NormalizeOptional(sharedPhone) != customerPhone)
        {
            return false;
        }

        PhoneVerified = true;
        LinkedAt = now;
        StoppedAt = null;
        return true;
    }

    public void Stop(DateTimeOffset now) => StoppedAt = now;

    public static string GenerateCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<char> chars = stackalloc char[8];
        for (var i = 0; i < chars.Length; i++)
        {
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        }

        return new string(chars);
    }

    public static string HashCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant())));
}

public enum ChatStage
{
    Idle = 1,
    AwaitingPhone = 2,
    Linked = 3,
}

/// <summary>Per-chat bot state with brute-force protection: 5 invalid codes → 1 hour block.</summary>
public sealed class TelegramChatState
{
    public const int MaxFailedCodes = 5;
    public static readonly TimeSpan BlockDuration = TimeSpan.FromHours(1);

    private TelegramChatState() { }

    public TelegramChatState(long chatId, DateTimeOffset now)
    {
        ChatId = chatId;
        UpdatedAt = now;
    }

    public long ChatId { get; private set; }
    public ChatStage Stage { get; private set; } = ChatStage.Idle;
    public Guid? PendingLinkId { get; private set; }
    public string Language { get; private set; } = Shops.Languages.Tajik;
    public int FailedCodeAttempts { get; private set; }
    public DateTimeOffset? BlockedUntil { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public bool IsBlocked(DateTimeOffset now) => BlockedUntil > now;

    public void RegisterFailedCode(DateTimeOffset now)
    {
        FailedCodeAttempts++;
        if (FailedCodeAttempts >= MaxFailedCodes)
        {
            BlockedUntil = now + BlockDuration;
            FailedCodeAttempts = 0;
        }

        UpdatedAt = now;
    }

    public void AwaitPhone(Guid linkId, DateTimeOffset now)
    {
        Stage = ChatStage.AwaitingPhone;
        PendingLinkId = linkId;
        FailedCodeAttempts = 0;
        UpdatedAt = now;
    }

    public void MarkLinked(DateTimeOffset now)
    {
        Stage = ChatStage.Linked;
        PendingLinkId = null;
        UpdatedAt = now;
    }

    public void Reset(DateTimeOffset now)
    {
        Stage = ChatStage.Idle;
        PendingLinkId = null;
        UpdatedAt = now;
    }

    public void SetLanguage(string language, DateTimeOffset now)
    {
        Language = Shops.Languages.Normalize(language);
        UpdatedAt = now;
    }
}

public enum NotificationStatus
{
    Pending = 1,
    Sent = 2,
    Failed = 3,
    Dead = 4,
    Skipped = 5,
}

public enum NotificationType
{
    OperationCreated = 1,
    Reminder = 2,
    LinkConfirmed = 3,
    LowStock = 4,
    ShiftDiscrepancy = 5,
}

/// <summary>Transactional outbox entry. Written in the same transaction as the business change.</summary>
public sealed class Notification : Entity, ITenantEntity
{
    public const int MaxAttempts = 5;

    private Notification() { }

    public Notification(Guid shopId, Guid? customerId, long chatId, NotificationType type, string text, Guid? operationId, string dedupKey, DateTimeOffset now)
    {
        ShopId = shopId;
        CustomerId = customerId;
        ChatId = chatId;
        Type = type;
        Text = text;
        OperationId = operationId;
        DedupKey = dedupKey;
        CreatedAt = now;
        NextAttemptAt = now;
    }

    public Guid ShopId { get; private set; }
    public Guid? CustomerId { get; private set; }
    public long ChatId { get; private set; }
    public NotificationType Type { get; private set; }
    public string Text { get; private set; } = string.Empty;
    public Guid? OperationId { get; private set; }
    public string DedupKey { get; private set; } = string.Empty;
    public NotificationStatus Status { get; private set; } = NotificationStatus.Pending;
    public int Attempts { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset? SentAt { get; private set; }

    public void MarkSent(DateTimeOffset now)
    {
        Status = NotificationStatus.Sent;
        SentAt = now;
        Attempts++;
        LastError = null;
    }

    /// <summary>Exponential backoff: 30s, 2m, 8m, 32m; after 5 attempts → dead-letter.</summary>
    public void MarkFailed(string error, DateTimeOffset now, bool permanent = false)
    {
        Attempts++;
        LastError = error.Length > 500 ? error[..500] : error;
        if (permanent || Attempts >= MaxAttempts)
        {
            Status = NotificationStatus.Dead;
            return;
        }

        Status = NotificationStatus.Failed;
        NextAttemptAt = now + Backoff(Attempts);
    }

    public void Skip(string reason)
    {
        Status = NotificationStatus.Skipped;
        LastError = reason;
    }

    /// <summary>Manual retry from the dead-letter list.</summary>
    public void Retry(DateTimeOffset now)
    {
        if (Status is not (NotificationStatus.Dead or NotificationStatus.Failed))
        {
            throw DomainException.Conflict(ErrorCodes.ValidationFailed);
        }

        Status = NotificationStatus.Pending;
        Attempts = 0;
        NextAttemptAt = now;
    }

    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(30 * Math.Pow(4, Math.Max(0, attempt - 1)));
}
