using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Domain.Common;
using HisobNavo.Domain.Ledger;
using HisobNavo.Domain.Notifications;
using HisobNavo.Domain.Platform;
using HisobNavo.Domain.Shops;
using Microsoft.EntityFrameworkCore;

namespace HisobNavo.Application.Notifications;

/// <summary>Normalized incoming Telegram message (parsed by Infrastructure from polling or webhook updates).</summary>
public sealed record TelegramIncoming(long ChatId, long? FromUserId, string? Text, string? ContactPhone, long? ContactUserId);

/// <summary>
/// Customer-facing bot. Runs in system context (the caller sets <see cref="CurrentUser.SetSystem"/>), but every query
/// is scoped to links of the incoming chat, so a chat only sees shops it was linked to by a valid invite + phone match.
/// </summary>
public sealed class TelegramBotService(IAppDbContext db, IClock clock, IAuditWriter audit, ITelegramClient telegram)
{
    private const int HistoryItems = 5;

    public async Task HandleAsync(TelegramIncoming msg, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var state = await db.TelegramChatStates.FirstOrDefaultAsync(s => s.ChatId == msg.ChatId, ct);
        if (state is null)
        {
            state = new TelegramChatState(msg.ChatId, now);
            db.TelegramChatStates.Add(state);
        }

        var reply = await RouteAsync(state, msg, now, ct);
        await db.SaveChangesAsync(ct);
        if (reply is not null)
        {
            await telegram.SendMessageAsync(msg.ChatId, reply.Value.Text, reply.Value.Markup, ct);
        }
    }

    private async Task<(string Text, object? Markup)?> RouteAsync(TelegramChatState state, TelegramIncoming msg, DateTimeOffset now, CancellationToken ct)
    {
        var lang = state.Language;
        if (state.IsBlocked(now))
        {
            return (BotTexts.Get(lang, "blocked"), null);
        }

        if (msg.ContactPhone is not null)
        {
            return await ContactAsync(state, msg, now, ct);
        }

        var text = msg.Text?.Trim() ?? string.Empty;
        var (command, arg) = SplitCommand(MenuCommand(text) ?? text);
        var linked = state.Stage == ChatStage.Linked;
        var menu = linked ? MainKeyboard(lang) : null;
        switch (command)
        {
            case "/start":
                return arg is null ? (BotTexts.Get(lang, "welcome"), null) : await CodeAsync(state, arg, now, ct);
            case "/balance":
                return (await BalanceAsync(state.ChatId, lang, ct), menu);
            case "/history":
                return (await HistoryAsync(state.ChatId, lang, ct), menu);
            case "/language":
                if (arg is not null && Languages.Supported.Contains(arg.ToLowerInvariant()))
                {
                    state.SetLanguage(arg.ToLowerInvariant(), now);
                    return (BotTexts.Get(state.Language, "language_set"), linked ? MainKeyboard(state.Language) : null);
                }

                return (BotTexts.Get(lang, "language_choose"), null);
            case "/stop":
                foreach (var link in await ActiveLinks(state.ChatId).ToListAsync(ct))
                {
                    link.Stop(now);
                }

                state.Reset(now);
                return (BotTexts.Get(lang, "stopped"), RemoveKeyboard);
            case "/help":
                return (BotTexts.Get(lang, "help"), menu);
            default:
                if (LooksLikeCode(text))
                {
                    return await CodeAsync(state, text, now, ct);
                }

                return (BotTexts.Get(lang, linked ? "help" : "welcome"), menu);
        }
    }

    private async Task<(string Text, object? Markup)> CodeAsync(TelegramChatState state, string code, DateTimeOffset now, CancellationToken ct)
    {
        var hash = TelegramLink.HashCode(code);
        var link = await db.TelegramLinks.FirstOrDefaultAsync(l => l.InviteCodeHash == hash && l.InviteExpiresAt > now, ct);
        if (link is null)
        {
            state.RegisterFailedCode(now);
            return (BotTexts.Get(state.Language, state.IsBlocked(now) ? "blocked" : "code_invalid"), null);
        }

        link.AttachChat(state.ChatId);
        state.AwaitPhone(link.Id, now);
        return (BotTexts.Get(state.Language, "share_phone"), PhoneKeyboard(state.Language));
    }

    private async Task<(string Text, object? Markup)> ContactAsync(TelegramChatState state, TelegramIncoming msg, DateTimeOffset now, CancellationToken ct)
    {
        var lang = state.Language;
        if (state.Stage != ChatStage.AwaitingPhone || state.PendingLinkId is not { } linkId)
        {
            return (BotTexts.Get(lang, "welcome"), RemoveKeyboard);
        }

        // Only the user's own contact is accepted (a forwarded contact has a different user id or none).
        if (msg.ContactUserId is null || msg.ContactUserId != msg.FromUserId)
        {
            return (BotTexts.Get(lang, "phone_not_own"), PhoneKeyboard(lang));
        }

        var link = await db.TelegramLinks.FirstOrDefaultAsync(l => l.Id == linkId && l.ChatId == state.ChatId, ct);
        var customer = link is null ? null : await db.Customers.FirstOrDefaultAsync(c => c.Id == link.CustomerId && c.ShopId == link.ShopId, ct);
        if (link is null || customer is null)
        {
            state.Reset(now);
            return (BotTexts.Get(lang, "code_invalid"), RemoveKeyboard);
        }

        if (!link.ConfirmPhone(customer.Phone, msg.ContactPhone!, now))
        {
            state.RegisterFailedCode(now);
            if (state.IsBlocked(now))
            {
                state.Reset(now);
                return (BotTexts.Get(lang, "blocked"), RemoveKeyboard);
            }

            return (BotTexts.Get(lang, "phone_mismatch"), PhoneKeyboard(lang));
        }

        customer.SetNotificationPreferences(true, lang);
        state.MarkLinked(now);
        var shopName = await db.Shops.Where(s => s.Id == link.ShopId).Select(s => s.Name).FirstAsync(ct);
        audit.Write(AuditActions.TelegramLinked, nameof(Customer), customer.Id, new { link.Id }, link.ShopId);
        return (BotTexts.Get(lang, "linked", shopName), MainKeyboard(lang));
    }

    private async Task<string> BalanceAsync(long chatId, string lang, CancellationToken ct)
    {
        var rows = await (from l in ActiveLinks(chatId)
                          join c in db.Customers on l.CustomerId equals c.Id
                          join s in db.Shops on l.ShopId equals s.Id
                          select new { ShopName = s.Name, c.Balance }).ToListAsync(ct);
        if (rows.Count == 0)
        {
            return BotTexts.Get(lang, "not_linked");
        }

        return string.Join('\n', rows.Select(r => r.Balance switch
        {
            > 0 => BotTexts.Get(lang, "balance_debt", r.ShopName, Format.Money(r.Balance, lang)),
            < 0 => BotTexts.Get(lang, "balance_advance", r.ShopName, Format.Money(-r.Balance, lang)),
            _ => BotTexts.Get(lang, "balance_zero", r.ShopName),
        }));
    }

    private async Task<string> HistoryAsync(long chatId, string lang, CancellationToken ct)
    {
        var links = await (from l in ActiveLinks(chatId)
                           join s in db.Shops on l.ShopId equals s.Id
                           select new { l.CustomerId, l.ShopId, s.Name, s.TimeZoneId }).ToListAsync(ct);
        if (links.Count == 0)
        {
            return BotTexts.Get(lang, "not_linked");
        }

        var parts = new List<string>();
        foreach (var link in links)
        {
            var tz = BusinessClock.Resolve(link.TimeZoneId);
            var ops = await db.Operations.AsNoTracking()
                .Where(o => o.ShopId == link.ShopId && o.CustomerId == link.CustomerId && o.DebtDelta != 0)
                .OrderByDescending(o => o.CreatedAt).Take(HistoryItems)
                .Select(o => new { o.Type, o.Amount, o.DebtDelta, o.CreatedAt }).ToListAsync(ct);
            parts.Add(BotTexts.Get(lang, "history_title", link.Name));
            parts.Add(ops.Count == 0
                ? BotTexts.Get(lang, "history_empty")
                : string.Join('\n', ops.Select(o => $"{Format.Date(o.CreatedAt, tz)} · {BotTexts.Get(lang, $"type_{o.Type}")} · {(o.DebtDelta > 0 ? "+" : "−")}{Format.Money(Math.Abs(o.DebtDelta), lang)}")));
        }

        return string.Join('\n', parts);
    }

    private IQueryable<TelegramLink> ActiveLinks(long chatId) =>
        db.TelegramLinks.Where(l => l.ChatId == chatId && l.PhoneVerified && l.StoppedAt == null);

    private static (string? Command, string? Arg) SplitCommand(string text)
    {
        if (!text.StartsWith('/'))
        {
            return (null, null);
        }

        var space = text.IndexOf(' ');
        var command = (space < 0 ? text : text[..space]).ToLowerInvariant();
        var at = command.IndexOf('@');
        if (at > 0)
        {
            command = command[..at];
        }

        var arg = space < 0 ? null : text[(space + 1)..].Trim();
        return (command, string.IsNullOrEmpty(arg) ? null : arg);
    }

    private static bool LooksLikeCode(string text) => text.Length == 8 && text.All(char.IsLetterOrDigit);

    /// <summary>Menu button labels map to commands in every language, so a keyboard sent before a language switch keeps working.</summary>
    internal static string? MenuCommand(string text)
    {
        if (text.Length == 0 || text.StartsWith('/'))
        {
            return null;
        }

        foreach (var texts in BotTexts.All.Values)
        {
            foreach (var (key, command) in MenuButtons)
            {
                if (string.Equals(texts[key], text, StringComparison.Ordinal))
                {
                    return command;
                }
            }
        }

        return null;
    }

    private static readonly (string Key, string Command)[] MenuButtons =
    [
        ("menu_balance", "/balance"),
        ("menu_history", "/history"),
        ("menu_help", "/help"),
    ];

    private static object MainKeyboard(string lang) => new
    {
        keyboard = new[]
        {
            new[] { new { text = BotTexts.Get(lang, "menu_balance") }, new { text = BotTexts.Get(lang, "menu_history") } },
            new[] { new { text = BotTexts.Get(lang, "menu_help") } },
        },
        resize_keyboard = true,
        is_persistent = true,
    };

    private static object PhoneKeyboard(string lang) => new
    {
        keyboard = new[] { new[] { new { text = BotTexts.Get(lang, "share_phone_button"), request_contact = true } } },
        resize_keyboard = true,
        one_time_keyboard = true,
    };

    private static readonly object RemoveKeyboard = new { remove_keyboard = true };
}
