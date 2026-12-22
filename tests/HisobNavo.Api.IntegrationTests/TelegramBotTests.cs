using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Common;
using HisobNavo.Application.Notifications;
using HisobNavo.Contracts;
using HisobNavo.Contracts.Ledger;
using Microsoft.Extensions.DependencyInjection;

namespace HisobNavo.Api.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class TelegramBotTests(ApiFactory factory)
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Encoded(string text) => JsonSerializer.Serialize(text, Json).Trim('"');

    private sealed class RecordingTelegram : ITelegramClient
    {
        public List<(long ChatId, string Text, string? Markup)> Sent { get; } = [];

        public bool IsConfigured => true;

        public string? BotUsername => "test_bot";

        public Task<TelegramSendResult> SendMessageAsync(long chatId, string text, object? replyMarkup, CancellationToken ct)
        {
            Sent.Add((chatId, text, replyMarkup is null ? null : JsonSerializer.Serialize(replyMarkup, Json)));
            return Task.FromResult(new TelegramSendResult(true, false, null));
        }
    }

    private async Task<(string Text, string? Markup)> SendAsync(RecordingTelegram tg, TelegramIncoming msg)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().SetSystem();
        var bot = ActivatorUtilities.CreateInstance<TelegramBotService>(scope.ServiceProvider, tg);
        await bot.HandleAsync(msg, CancellationToken.None);
        var last = tg.Sent[^1];
        return (last.Text, last.Markup);
    }

    private static HttpRequestMessage Post<T>(string url, T body)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        msg.Headers.Add(Headers.IdempotencyKey, Guid.NewGuid().ToString());
        return msg;
    }

    [Fact]
    public async Task Linked_chat_gets_menu_keyboard_and_menu_buttons_work()
    {
        var (client, _) = await factory.RegisterShopAsync("Bot shop");
        var phone = ApiFactory.NewPhone();
        var created = await client.SendAsync(Post("/api/v1/customers", new SaveCustomerRequest("Bot customer", phone, null, null, true, "ru", null)));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var customer = (await created.Content.ReadFromJsonAsync<CustomerDto>())!;
        (await client.SendAsync(Post("/api/v1/operations", new CreateOperationRequest(customer.Id, "DebtIssue", 75m, null, null, null, false, false)))).EnsureSuccessStatusCode();
        var invite = await client.SendAsync(Post($"/api/v1/customers/{customer.Id}/telegram-invite", new { }));
        var code = (await invite.Content.ReadFromJsonAsync<TelegramInviteResponse>())!.Code;

        var tg = new RecordingTelegram();
        var chatId = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var userId = chatId;

        // Before linking, menu labels are not treated as commands with data: the bot answers "not linked" without a menu.
        var early = await SendAsync(tg, new TelegramIncoming(chatId, userId, BotTexts.Get("tg", "menu_balance"), null, null));
        Assert.Equal(BotTexts.Get("tg", "not_linked"), early.Text);
        Assert.Null(early.Markup);

        var start = await SendAsync(tg, new TelegramIncoming(chatId, userId, "/start " + code, null, null));
        Assert.Contains("request_contact", start.Markup);

        var linked = await SendAsync(tg, new TelegramIncoming(chatId, userId, null, phone, userId));
        Assert.Contains("Bot shop", linked.Text);
        Assert.Contains(Encoded(BotTexts.Get("tg", "menu_balance")), linked.Markup);
        Assert.Contains("is_persistent", linked.Markup);

        // Button labels from any language resolve to the command.
        var balance = await SendAsync(tg, new TelegramIncoming(chatId, userId, BotTexts.Get("ru", "menu_balance"), null, null));
        Assert.Contains("Bot shop", balance.Text);
        Assert.Contains("75", balance.Text);
        Assert.Contains("keyboard", balance.Markup);

        var history = await SendAsync(tg, new TelegramIncoming(chatId, userId, BotTexts.Get("tg", "menu_history"), null, null));
        Assert.Contains("75", history.Text);

        var stop = await SendAsync(tg, new TelegramIncoming(chatId, userId, "/stop", null, null));
        Assert.Contains("remove_keyboard", stop.Markup);
    }
}
