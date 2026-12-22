using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Notifications;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HisobNavo.Infrastructure.Telegram;

public enum TelegramMode
{
    /// <summary>Long polling — local development.</summary>
    Polling,

    /// <summary>Webhook with secret header — production.</summary>
    Webhook,

    Disabled,
}

/// <summary>Bot settings. The token and webhook secret come only from environment variables / user-secrets, never from Git.</summary>
public sealed class TelegramOptions
{
    public const string Section = "Telegram";

    public string? BotToken { get; set; }

    public string? BotUsername { get; set; }

    public TelegramMode Mode { get; set; } = TelegramMode.Polling;

    /// <summary>Public HTTPS URL of the webhook endpoint (prod), e.g. https://example.tj/api/v1/telegram/webhook.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>Value of the X-Telegram-Bot-Api-Secret-Token header (1–256 chars, A-Z a-z 0-9 _ -).</summary>
    public string? WebhookSecret { get; set; }

    public string ApiBaseUrl { get; set; } = "https://api.telegram.org";
}

/// <summary>Thin Telegram Bot API client. Never logs the token or message texts.</summary>
public sealed class TelegramClient(HttpClient http, IOptions<TelegramOptions> options, ILogger<TelegramClient> logger) : ITelegramClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly TelegramOptions _options = options.Value;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_options.BotToken) && _options.Mode != TelegramMode.Disabled;

    public string? BotUsername => _options.BotUsername;

    public async Task<TelegramSendResult> SendMessageAsync(long chatId, string text, object? replyMarkup, CancellationToken ct)
    {
        if (!IsConfigured)
        {
            return new TelegramSendResult(false, false, "not_configured");
        }

        try
        {
            var response = await CallAsync("sendMessage", new { ChatId = chatId, Text = text, ReplyMarkup = replyMarkup }, ct);
            if (response.Ok)
            {
                return new TelegramSendResult(true, false, null);
            }

            // 403: bot blocked by user / 400: chat not found → retrying is pointless.
            var permanent = response.ErrorCode is 403 or 400;
            return new TelegramSendResult(false, permanent, $"tg_{response.ErrorCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested)
            {
                throw;
            }

            logger.LogWarning("Telegram sendMessage failed: {Error}", ex.GetType().Name);
            return new TelegramSendResult(false, false, "network");
        }
    }

    public async Task<IReadOnlyList<JsonElement>> GetUpdatesAsync(long offset, int timeoutSeconds, CancellationToken ct)
    {
        var response = await CallAsync("getUpdates", new { Offset = offset, Timeout = timeoutSeconds, AllowedUpdates = new[] { "message" } }, ct);
        return response is { Ok: true, Result.ValueKind: JsonValueKind.Array } ? response.Result.EnumerateArray().Select(e => e.Clone()).ToList() : [];
    }

    public async Task<bool> DeleteWebhookAsync(CancellationToken ct) => (await CallAsync("deleteWebhook", new { DropPendingUpdates = false }, ct)).Ok;

    public async Task<bool> SetWebhookAsync(string url, string secret, CancellationToken ct) =>
        (await CallAsync("setWebhook", new { Url = url, SecretToken = secret, AllowedUpdates = new[] { "message" } }, ct)).Ok;

    private async Task<TelegramApiResponse> CallAsync(string method, object payload, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync($"{_options.ApiBaseUrl.TrimEnd('/')}/bot{_options.BotToken}/{method}", payload, Json, ct);
        return await response.Content.ReadFromJsonAsync<TelegramApiResponse>(Json, ct) ?? new TelegramApiResponse(false, (int)response.StatusCode, null, default);
    }

    private sealed record TelegramApiResponse(bool Ok, int? ErrorCode, string? Description, JsonElement Result);
}

/// <summary>Maps a Telegram Update JSON (from polling or webhook) to the bot's input model. Unsupported updates → null.</summary>
public static class TelegramUpdateParser
{
    public static TelegramIncoming? Parse(JsonElement update)
    {
        if (!update.TryGetProperty("message", out var message) || !message.TryGetProperty("chat", out var chat) || !chat.TryGetProperty("id", out var chatId))
        {
            return null;
        }

        // Only private chats: the bot shows personal balances.
        if (chat.TryGetProperty("type", out var type) && type.GetString() != "private")
        {
            return null;
        }

        long? fromId = message.TryGetProperty("from", out var from) && from.TryGetProperty("id", out var fid) ? fid.GetInt64() : null;
        var text = message.TryGetProperty("text", out var t) ? t.GetString() : null;
        string? phone = null;
        long? contactUserId = null;
        if (message.TryGetProperty("contact", out var contact))
        {
            phone = contact.TryGetProperty("phone_number", out var p) ? p.GetString() : null;
            contactUserId = contact.TryGetProperty("user_id", out var u) ? u.GetInt64() : null;
        }

        return new TelegramIncoming(chatId.GetInt64(), fromId, text, phone, contactUserId);
    }

    public static long? UpdateId(JsonElement update) => update.TryGetProperty("update_id", out var id) ? id.GetInt64() : null;
}
