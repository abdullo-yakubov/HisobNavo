using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Billing;
using HisobNavo.Application.Notifications;
using HisobNavo.Application.Reports;
using HisobNavo.Domain.Common;
using HisobNavo.Infrastructure.Telegram;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace HisobNavo.Infrastructure.Background;

/// <summary>
/// Base for periodic jobs. Each run gets its own DI scope in system context; failures are logged and the loop continues.
/// Jobs run inside the API process (no separate Worker host for the MVP — see ADR-0004).
/// </summary>
public abstract class PeriodicJob(IServiceScopeFactory scopes, ILogger logger) : BackgroundService
{
    protected abstract string Name { get; }

    protected abstract TimeSpan NextDelay(DateTimeOffset nowUtc);

    protected virtual TimeSpan InitialDelay => TimeSpan.FromSeconds(15);

    protected abstract Task RunAsync(IServiceProvider services, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    scope.ServiceProvider.GetRequiredService<CurrentUser>().SetSystem();
                    await RunAsync(scope.ServiceProvider, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Background job {Job} failed", Name);
                }

                await Task.Delay(NextDelay(DateTimeOffset.UtcNow), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }
}

/// <summary>Delivers pending notifications (outbox) with exponential backoff; dead-letters after 5 attempts.</summary>
public sealed class OutboxJob(IServiceScopeFactory scopes, ILogger<OutboxJob> logger) : PeriodicJob(scopes, logger)
{
    protected override string Name => "outbox";

    protected override TimeSpan NextDelay(DateTimeOffset nowUtc) => TimeSpan.FromSeconds(10);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var dispatcher = services.GetRequiredService<OutboxDispatcher>();
        while (await dispatcher.DispatchAsync(50, ct) == 50 && !ct.IsCancellationRequested)
        {
            // Drain the backlog in batches.
        }
    }
}

/// <summary>Nightly balance reconciliation at 03:00 business time (Asia/Dushanbe).</summary>
public sealed class ReconciliationJob(IServiceScopeFactory scopes, ILogger<ReconciliationJob> logger) : PeriodicJob(scopes, logger)
{
    protected override string Name => "reconciliation";

    protected override TimeSpan InitialDelay => UntilLocalTime(DateTimeOffset.UtcNow, 3);

    protected override TimeSpan NextDelay(DateTimeOffset nowUtc) => UntilLocalTime(nowUtc, 3);

    protected override async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var result = await services.GetRequiredService<ReconciliationService>().RunAsync(ct);
        logger.LogInformation("Reconciliation finished: {@Result}", result);
    }

    internal static TimeSpan UntilLocalTime(DateTimeOffset nowUtc, int hour)
    {
        var tz = BusinessClock.Resolve(BusinessClock.DefaultTimeZoneId);
        var local = TimeZoneInfo.ConvertTime(nowUtc, tz);
        var target = new DateTimeOffset(local.Date.AddHours(hour), local.Offset);
        if (target <= local)
        {
            target = target.AddDays(1);
        }

        return target - local;
    }
}

/// <summary>Marks subscriptions past their period end as PastDue (effective plan falls back to Free; data is kept).</summary>
public sealed class BillingExpiryJob(IServiceScopeFactory scopes, ILogger<BillingExpiryJob> logger) : PeriodicJob(scopes, logger)
{
    protected override string Name => "billing-expiry";

    protected override TimeSpan NextDelay(DateTimeOffset nowUtc) => TimeSpan.FromHours(1);

    protected override Task RunAsync(IServiceProvider services, CancellationToken ct) => services.GetRequiredService<BillingService>().ExpireAsync(ct);
}

/// <summary>Development transport: long polling. In webhook mode it only registers the webhook once at startup.</summary>
public sealed class TelegramTransportJob(IServiceScopeFactory scopes, TelegramClient client, IOptions<TelegramOptions> options, ILogger<TelegramTransportJob> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var opt = options.Value;
        if (!client.IsConfigured)
        {
            logger.LogInformation("Telegram bot is not configured; transport disabled");
            return;
        }

        try
        {
            if (opt.Mode == TelegramMode.Webhook)
            {
                if (!string.IsNullOrWhiteSpace(opt.WebhookUrl) && !string.IsNullOrWhiteSpace(opt.WebhookSecret))
                {
                    var ok = await client.SetWebhookAsync(opt.WebhookUrl, opt.WebhookSecret, stoppingToken);
                    logger.LogInformation("Telegram webhook registration: {Result}", ok ? "ok" : "failed");
                }
                else
                {
                    logger.LogWarning("Telegram webhook mode requires WebhookUrl and WebhookSecret");
                }

                return;
            }

            await client.DeleteWebhookAsync(stoppingToken);
            long offset = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    var updates = await client.GetUpdatesAsync(offset, 25, stoppingToken);
                    foreach (var update in updates)
                    {
                        offset = Math.Max(offset, (TelegramUpdateParser.UpdateId(update) ?? 0) + 1);
                        if (TelegramUpdateParser.Parse(update) is { } incoming)
                        {
                            await HandleAsync(incoming, stoppingToken);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Telegram polling error: {Error}", ex.GetType().Name);
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Graceful shutdown.
        }
    }

    private async Task HandleAsync(TelegramIncoming incoming, CancellationToken ct)
    {
        try
        {
            await TelegramUpdateHandler.HandleAsync(scopes, incoming, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Telegram update handling failed");
        }
    }
}

/// <summary>Shared by polling and the webhook endpoint: one scope per update, system context.</summary>
public static class TelegramUpdateHandler
{
    public static async Task HandleAsync(IServiceScopeFactory scopes, TelegramIncoming incoming, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().SetSystem();
        await scope.ServiceProvider.GetRequiredService<TelegramBotService>().HandleAsync(incoming, ct);
    }
}
