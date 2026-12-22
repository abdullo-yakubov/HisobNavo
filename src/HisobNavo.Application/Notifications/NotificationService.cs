using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Ledger;
using HisobNavo.Contracts.Platform;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Identity;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace HisobNavo.Application.Notifications;

/// <summary>Writes outbox entries in the same unit of work as the business change.</summary>
public sealed class NotificationComposer(IAppDbContext db, IClock clock)
{
    /// <summary>Enqueues a Telegram message for a customer operation if the customer consented and has an active link.</summary>
    public async Task EnqueueForOperationAsync(Shop shop, Customer customer, Operation op, CancellationToken ct)
    {
        if (!customer.NotificationsConsent || op.DebtDelta == 0)
        {
            return;
        }

        var link = await db.TelegramLinks.Where(l => l.CustomerId == customer.Id && l.ChatId != null && l.PhoneVerified && l.StoppedAt == null)
            .OrderByDescending(l => l.LinkedAt).FirstOrDefaultAsync(ct);
        if (link?.ChatId is not { } chatId)
        {
            return;
        }

        var lang = customer.Language;
        var balance = Format.Money(Math.Max(customer.Balance, 0m), lang);
        var amount = Format.Money(op.Amount, lang);
        var text = op.Type == OperationType.Reversal
            ? BotTexts.Get(lang, "op_Reversal", shop.Name, op.ReversalReason, balance)
            : BotTexts.Get(lang, $"op_{op.Type}", shop.Name, amount, balance);
        db.Notifications.Add(new Notification(shop.Id, customer.Id, chatId, NotificationType.OperationCreated, text, op.Id, $"op:{op.Id}", clock.UtcNow));
    }
}

public sealed class NotificationService(
    IAppDbContext db,
    ICurrentUser current,
    IClock clock,
    IAuditWriter audit,
    ITelegramClient telegram)
{
    public async Task<TelegramInviteResponse> CreateInviteAsync(Guid customerId, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct) ?? throw DomainException.NotFound(ErrorCodes.CustomerNotFound);
        if (customer.Phone is null)
        {
            throw new DomainException(ErrorCodes.PhoneInvalid);
        }

        var now = clock.UtcNow;
        var pending = await db.TelegramLinks.Where(l => l.CustomerId == customerId && l.InviteCodeHash != null).ToListAsync(ct);
        pending.ForEach(l => l.Stop(now));

        var code = TelegramLink.GenerateCode();
        var link = new TelegramLink(current.ShopId, customerId, TelegramLink.HashCode(code), now);
        db.TelegramLinks.Add(link);
        audit.Write(AuditActions.TelegramInvite, nameof(Customer), customerId);
        await db.SaveChangesAsync(ct);
        var deepLink = telegram.BotUsername is { Length: > 0 } bot ? $"https://t.me/{bot}?start={code}" : string.Empty;
        return new TelegramInviteResponse(code, deepLink, link.InviteExpiresAt!.Value);
    }

    /// <summary>Manual reminder; at most once per 24 hours per customer.</summary>
    public async Task SendReminderAsync(Guid customerId, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var customer = await db.Customers.FirstOrDefaultAsync(c => c.Id == customerId, ct) ?? throw DomainException.NotFound(ErrorCodes.CustomerNotFound);
        var now = clock.UtcNow;
        if (!customer.NotificationsConsent)
        {
            throw DomainException.Conflict(ErrorCodes.NotificationsDisabled);
        }

        if (!customer.CanRemind(now))
        {
            throw DomainException.Conflict(ErrorCodes.ReminderTooSoon);
        }

        if (customer.Balance <= 0)
        {
            throw DomainException.Conflict(ErrorCodes.ValidationFailed);
        }

        var link = await db.TelegramLinks.Where(l => l.CustomerId == customerId && l.ChatId != null && l.PhoneVerified && l.StoppedAt == null)
            .FirstOrDefaultAsync(ct) ?? throw DomainException.Conflict(ErrorCodes.TelegramNotLinked);
        var shop = await db.GetShopAsync(current.ShopId, ct);
        var amount = Format.Money(customer.Balance, customer.Language);
        var text = shop.ReminderTemplate is { Length: > 0 } template
            ? template.Replace("{name}", customer.Name, StringComparison.Ordinal).Replace("{amount}", amount, StringComparison.Ordinal).Replace("{shop}", shop.Name, StringComparison.Ordinal)
            : BotTexts.Get(customer.Language, "reminder", shop.Name, amount);
        customer.MarkReminded(now);
        db.Notifications.Add(new Notification(shop.Id, customer.Id, link.ChatId!.Value, NotificationType.Reminder, text, null, $"rem:{customer.Id}:{now:yyyyMMddHH}", now));
        await db.SaveChangesAsync(ct);
    }

    public async Task<PagedResult<NotificationDto>> ListAsync(string? status, int page, int pageSize, CancellationToken ct)
    {
        current.Require(Permission.CustomersManage);
        var query = db.Notifications.AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var parsed = EnumParse.Parse<NotificationStatus>(status);
            query = query.Where(n => n.Status == parsed);
        }

        var paged = await query.OrderByDescending(n => n.CreatedAt).ToPagedAsync(page, pageSize, ct);
        var ids = paged.Items.Where(n => n.CustomerId != null).Select(n => n.CustomerId!.Value).Distinct().ToList();
        var names = await db.Customers.Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Name, ct);
        var items = paged.Items.Select(n => new NotificationDto(n.Id, n.CustomerId, n.CustomerId is { } c ? names.GetValueOrDefault(c) : null,
            n.Type.ToString(), n.Status.ToString(), n.Attempts, n.LastError, n.CreatedAt, n.SentAt)).ToList();
        return new PagedResult<NotificationDto>(items, paged.Total, paged.Page, paged.PageSize);
    }

    public async Task RetryAsync(Guid id, CancellationToken ct)
    {
        current.Require(Permission.SettingsManage);
        var n = await db.Notifications.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw DomainException.NotFound(ErrorCodes.NotificationNotFound);
        n.Retry(clock.UtcNow);
        audit.Write(AuditActions.NotificationRetry, nameof(Notification), id);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>Outbox dispatcher (runs in a background service under system context).</summary>
public sealed class OutboxDispatcher(IAppDbContext db, IClock clock, ITelegramClient telegram, ILogger<OutboxDispatcher> logger)
{
    public async Task<int> DispatchAsync(int batchSize, CancellationToken ct)
    {
        if (!telegram.IsConfigured)
        {
            return 0;
        }

        var now = clock.UtcNow;
        var batch = await db.Notifications
            .Where(n => (n.Status == NotificationStatus.Pending || n.Status == NotificationStatus.Failed) && n.NextAttemptAt <= now)
            .OrderBy(n => n.NextAttemptAt).Take(batchSize).ToListAsync(ct);
        foreach (var n in batch)
        {
            // Re-check the link at send time: the customer may have pressed /stop.
            var active = n.Type == NotificationType.LinkConfirmed || await db.TelegramLinks.AnyAsync(
                l => l.ShopId == n.ShopId && l.CustomerId == n.CustomerId && l.ChatId == n.ChatId && l.PhoneVerified && l.StoppedAt == null, ct);
            if (!active)
            {
                n.Skip("link_inactive");
                continue;
            }

            var result = await telegram.SendMessageAsync(n.ChatId, n.Text, null, ct);
            if (result.Success)
            {
                n.MarkSent(clock.UtcNow);
            }
            else
            {
                n.MarkFailed(result.Error ?? "send_failed", clock.UtcNow, result.Permanent);
                logger.LogWarning("Notification {NotificationId} failed (attempt {Attempt}): {Error}", n.Id, n.Attempts, result.Error);
            }
        }

        await db.SaveChangesAsync(ct);
        return batch.Count;
    }
}
