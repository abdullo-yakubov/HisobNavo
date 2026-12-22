using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HisobNavo.Api.Hosting;
using HisobNavo.Application.Assistant;
using HisobNavo.Application.Billing;
using HisobNavo.Application.Data;
using HisobNavo.Application.Partner;
using HisobNavo.Application.Reports;
using HisobNavo.Application.Support;
using HisobNavo.Application.Sync;
using HisobNavo.Contracts;
using HisobNavo.Domain.Common;
using HisobNavo.Infrastructure.Background;
using HisobNavo.Infrastructure.Telegram;
using Microsoft.Extensions.Options;

namespace HisobNavo.Api.Endpoints;

public static class PlatformEndpoints
{
    private const long MaxImportBytes = 5 * 1024 * 1024;
    private const string XlsxContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly TimeZoneInfo Dushanbe = TimeZoneInfo.FindSystemTimeZoneById("Asia/Dushanbe");

    public static RouteGroupBuilder MapReports(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/reports").WithTags("Reports");
        g.MapGet("/dashboard", async (Guid? branchId, ReportService s, CancellationToken ct) => TypedResults.Ok(await s.DashboardAsync(branchId, ct)));
        g.MapGet("/debt-aging", async (ReportService s, CancellationToken ct) => TypedResults.Ok(await s.DebtAgingAsync(ct)));
        g.MapGet("/pnl", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.PnlAsync(f, t, branchId, ct));
        });
        g.MapGet("/abc", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.AbcAsync(f, t, branchId, ct));
        });
        g.MapGet("/hourly", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.HourlyAsync(f, t, branchId, ct));
        });
        g.MapGet("/daily", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.DailyAsync(f, t, branchId, ct));
        });
        g.MapGet("/staff", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.StaffAsync(f, t, branchId, ct));
        });
        g.MapGet("/payment-methods", async (DateOnly? from, DateOnly? to, Guid? branchId, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.PaymentMethodsAsync(f, t, branchId, ct));
        });
        g.MapGet("/accounts", async (DateOnly? from, DateOnly? to, ReportService s, CancellationToken ct) =>
        {
            var (f, t) = Period(from, to);
            return TypedResults.Ok(await s.AccountsAsync(f, t, ct));
        });
        return api;
    }

    public static RouteGroupBuilder MapPlatform(this RouteGroupBuilder api)
    {
        var a = api.MapGroup("/assistant").WithTags("Assistant").RequireRateLimiting(RateLimits.Assistant);
        a.MapPost("/ask", async (AssistantAskRequest r, AssistantService s, CancellationToken ct) => TypedResults.Ok(await s.AskAsync(r, ct)));
        a.MapPost("/purchase-draft/confirm", async (ConfirmPurchaseDraftRequest r, AssistantService s, CancellationToken ct) => TypedResults.Ok(await s.ConfirmPurchaseDraftAsync(r, ct)));

        var sp = api.MapGroup("/support").WithTags("Support");
        sp.MapGet("/", async (SupportService s, CancellationToken ct) => TypedResults.Ok(await s.ListAsync(ct)));
        sp.MapPost("/", async (CreateSupportTicketRequest r, SupportService s, CancellationToken ct) => TypedResults.Ok(await s.CreateAsync(r, ct)));
        sp.MapPost("/{id:guid}/close", async (Guid id, SupportService s, CancellationToken ct) => { await s.CloseAsync(id, ct); return TypedResults.NoContent(); });
        // Platform-admin only (checked in SupportService).
        sp.MapGet("/admin", async (bool? includeClosed, SupportService s, CancellationToken ct) => TypedResults.Ok(await s.AdminListAsync(includeClosed ?? false, ct)));
        sp.MapPost("/admin/{id:guid}/reply", async (Guid id, SupportReplyRequest r, SupportService s, CancellationToken ct) => TypedResults.Ok(await s.ReplyAsync(id, r, ct)));
        sp.MapPost("/admin/{id:guid}/close", async (Guid id, SupportService s, CancellationToken ct) => { await s.AdminCloseAsync(id, ct); return TypedResults.NoContent(); });

        // Owner-managed partner API keys; the secret is returned only by the create call.
        var pk = api.MapGroup("/partner-keys").WithTags("Partner API keys");
        pk.MapGet("/", async (PartnerKeyService s, CancellationToken ct) => TypedResults.Ok(await s.ListAsync(ct)));
        pk.MapPost("/", async (CreateApiKeyRequest r, PartnerKeyService s, CancellationToken ct) => TypedResults.Ok(await s.CreateAsync(r, ct)));
        pk.MapPost("/{id:guid}/revoke", async (Guid id, PartnerKeyService s, CancellationToken ct) => { await s.RevokeAsync(id, ct); return TypedResults.NoContent(); });

        var b = api.MapGroup("/billing").WithTags("Billing");
        b.MapGet("/plans", () => TypedResults.Ok(BillingService.Plans())).AllowAnonymous();
        b.MapGet("/", async (BillingService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(ct)));
        b.MapPost("/request", async (RequestPlanRequest r, BillingService s, CancellationToken ct) => TypedResults.Ok(await s.RequestPlanAsync(r, ct)));
        b.MapPost("/invoices/{id:guid}/cancel", async (Guid id, BillingService s, CancellationToken ct) => { await s.CancelInvoiceAsync(id, ct); return TypedResults.NoContent(); });
        // Platform-admin only (checked in BillingService): manual payment confirmation.
        b.MapGet("/admin/pending", async (BillingService s, CancellationToken ct) => TypedResults.Ok(await s.PendingAsync(ct)));
        b.MapPost("/admin/invoices/{id:guid}/paid", async (Guid id, MarkInvoicePaidRequest r, BillingService s, CancellationToken ct) => TypedResults.Ok(await s.MarkPaidAsync(id, r, ct)));

        api.MapPost("/sync", async (SyncBatchRequest r, SyncService s, CancellationToken ct) => TypedResults.Ok(await s.ApplyAsync(r, ct)))
            .WithTags("Sync").RequireRateLimiting(RateLimits.Sync);

        var d = api.MapGroup("/data").WithTags("Import/Export");
        d.MapPost("/import/{kind}", async (string kind, IFormFile file, ImportExportService s, CancellationToken ct) =>
        {
            if (file.Length is 0 or > MaxImportBytes)
            {
                throw new DomainException(ErrorCodes.ImportInvalid);
            }

            await using var stream = file.OpenReadStream();
            var result = kind switch
            {
                "customers" => await s.ImportCustomersAsync(stream, ct),
                "products" => await s.ImportProductsAsync(stream, ct),
                _ => throw new DomainException(ErrorCodes.ImportInvalid),
            };
            return TypedResults.Ok(result);
        }).DisableAntiforgery();
        d.MapGet("/templates/{kind}", (string kind, ImportExportService s) =>
            TypedResults.File(s.Template(kind), XlsxContentType, $"{kind}-template.xlsx"));
        d.MapGet("/export/{kind}", async (string kind, DateOnly? from, DateOnly? to, ImportExportService s, CancellationToken ct) =>
        {
            var (content, name) = await s.ExportAsync(kind, from, to, ct);
            return TypedResults.File(content, XlsxContentType, name);
        });
        return api;
    }

    public static RouteGroupBuilder MapTelegramWebhook(this RouteGroupBuilder api)
    {
        api.MapPost("/telegram/webhook", async (HttpRequest http, IOptions<TelegramOptions> options, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var o = options.Value;
            if (o.Mode != TelegramMode.Webhook || string.IsNullOrEmpty(o.WebhookSecret) ||
                !SecretEquals(http.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString(), o.WebhookSecret))
            {
                return Results.Unauthorized();
            }

            JsonElement update;
            try
            {
                update = await JsonSerializer.DeserializeAsync<JsonElement>(http.Body, cancellationToken: ct);
            }
            catch (JsonException)
            {
                return Results.BadRequest();
            }

            if (TelegramUpdateParser.Parse(update) is { } incoming)
            {
                await TelegramUpdateHandler.HandleAsync(scopes, incoming, ct);
            }

            // Always 200 so Telegram does not redeliver updates we intentionally ignore.
            return Results.Ok();
        }).AllowAnonymous().ExcludeFromDescription();
        return api;
    }

    internal static bool SecretEquals(string provided, string expected) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(expected));

    /// <summary>Defaults to the current month in shop time (Asia/Dushanbe).</summary>
    private static (DateOnly From, DateOnly To) Period(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Dushanbe).DateTime);
        var t = to ?? today;
        var f = from ?? new DateOnly(t.Year, t.Month, 1);
        return f <= t ? (f, t) : throw new DomainException(ErrorCodes.ValidationFailed);
    }
}
