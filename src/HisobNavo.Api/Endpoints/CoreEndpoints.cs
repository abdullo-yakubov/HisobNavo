using HisobNavo.Api.Hosting;
using HisobNavo.Application.Identity;
using HisobNavo.Application.Ledger;
using HisobNavo.Application.Notifications;
using HisobNavo.Application.Shops;
using HisobNavo.Contracts;

namespace HisobNavo.Api.Endpoints;

public sealed record SetLanguageRequest(string Language);

public static class CoreEndpoints
{
    public static RouteGroupBuilder MapAuth(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/auth").WithTags("Auth");
        g.MapPost("/register", async (RegisterRequest r, AuthService s, CancellationToken ct) => TypedResults.Ok(await s.RegisterAsync(r, ct)))
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth);
        g.MapPost("/login", async (LoginRequest r, AuthService s, CancellationToken ct) => TypedResults.Ok(await s.LoginAsync(r, ct)))
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth);
        g.MapPost("/refresh", async (RefreshRequest r, AuthService s, CancellationToken ct) => TypedResults.Ok(await s.RefreshAsync(r, ct)))
            .AllowAnonymous().RequireRateLimiting(RateLimits.Auth);
        g.MapPost("/logout", async (LogoutRequest r, AuthService s, CancellationToken ct) => { await s.LogoutAsync(r, ct); return TypedResults.NoContent(); })
            .AllowAnonymous();
        g.MapPost("/change-password", async (ChangePasswordRequest r, AuthService s, CancellationToken ct) => { await s.ChangePasswordAsync(r, ct); return TypedResults.NoContent(); });
        g.MapGet("/me", async (AuthService s, CancellationToken ct) => TypedResults.Ok(await s.MeAsync(ct)));
        g.MapGet("/shops", async (AuthService s, CancellationToken ct) => TypedResults.Ok(await s.MyShopsAsync(ct)));
        g.MapPut("/language", async (SetLanguageRequest r, AuthService s, CancellationToken ct) => { await s.SetLanguageAsync(r.Language, ct); return TypedResults.NoContent(); });
        return api;
    }

    public static RouteGroupBuilder MapShop(this RouteGroupBuilder api)
    {
        var g = api.MapGroup("/shop").WithTags("Shop");
        g.MapGet("/settings", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.GetSettingsAsync(ct)));
        g.MapPut("/settings", async (ShopSettingsDto r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.UpdateSettingsAsync(r, ct)));
        g.MapGet("/onboarding", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.OnboardingAsync(ct)));
        g.MapGet("/audit", async (int? page, int? pageSize, string? action, ShopService s, CancellationToken ct) =>
            TypedResults.Ok(await s.AuditAsync(page ?? 1, pageSize ?? 50, action, ct)));

        g.MapGet("/members", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.MembersAsync(ct)));
        g.MapPost("/members", async (InviteMemberRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.InviteMemberAsync(r, ct)));
        g.MapPut("/members/{userId:guid}", async (Guid userId, UpdateMemberRequest r, ShopService s, CancellationToken ct) => { await s.UpdateMemberAsync(userId, r, ct); return TypedResults.NoContent(); });

        g.MapGet("/branches", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.BranchesAsync(ct)));
        g.MapPost("/branches", async (SaveBranchRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreateBranchAsync(r, ct)));
        g.MapPut("/branches/{id:guid}", async (Guid id, SaveBranchRequest r, ShopService s, CancellationToken ct) => { await s.UpdateBranchAsync(id, r, ct); return TypedResults.NoContent(); });

        g.MapGet("/warehouses", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.WarehousesAsync(ct)));
        g.MapPost("/warehouses", async (CreateWarehouseRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreateWarehouseAsync(r, ct)));

        g.MapGet("/accounts", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.AccountsAsync(ct)));
        g.MapPost("/accounts", async (SaveMoneyAccountRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreateAccountAsync(r, ct)));
        g.MapPut("/accounts/{id:guid}", async (Guid id, SaveMoneyAccountRequest r, ShopService s, CancellationToken ct) => { await s.UpdateAccountAsync(id, r, ct); return TypedResults.NoContent(); });

        g.MapGet("/payment-methods", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.PaymentMethodsAsync(ct)));
        g.MapPost("/payment-methods", async (SavePaymentMethodRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreatePaymentMethodAsync(r, ct)));
        g.MapPut("/payment-methods/{id:guid}", async (Guid id, SavePaymentMethodRequest r, ShopService s, CancellationToken ct) => { await s.UpdatePaymentMethodAsync(id, r, ct); return TypedResults.NoContent(); });

        g.MapGet("/deduction-rules", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.DeductionRulesAsync(ct)));
        g.MapPost("/deduction-rules", async (CreateDeductionRuleRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreateDeductionRuleAsync(r, ct)));

        g.MapGet("/expense-categories", async (ShopService s, CancellationToken ct) => TypedResults.Ok(await s.ExpenseCategoriesAsync(ct)));
        g.MapPost("/expense-categories", async (SaveExpenseCategoryRequest r, ShopService s, CancellationToken ct) => TypedResults.Ok(await s.CreateExpenseCategoryAsync(r, ct)));
        g.MapPut("/expense-categories/{id:guid}", async (Guid id, SaveExpenseCategoryRequest r, ShopService s, CancellationToken ct) => { await s.UpdateExpenseCategoryAsync(id, r, ct); return TypedResults.NoContent(); });
        return api;
    }

    public static RouteGroupBuilder MapLedger(this RouteGroupBuilder api)
    {
        var c = api.MapGroup("/customers").WithTags("Customers");
        c.MapGet("/", async (string? search, string? filter, string? sort, int? page, int? pageSize, CustomerService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(search, filter, sort, page ?? 1, pageSize ?? 50, ct)));
        c.MapGet("/{id:guid}", async (Guid id, CustomerService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        c.MapPost("/", async (SaveCustomerRequest r, HttpRequest http, CustomerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.CreateAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/customers/{x.Id}"));
        c.MapPut("/{id:guid}", async (Guid id, SaveCustomerRequest r, CustomerService s, CancellationToken ct) => TypedResults.Ok(await s.UpdateAsync(id, r, ct)));
        c.MapPost("/{id:guid}/archive", async (Guid id, CustomerService s, CancellationToken ct) => { await s.ArchiveAsync(id, ct); return TypedResults.NoContent(); });
        c.MapPost("/{id:guid}/restore", async (Guid id, CustomerService s, CancellationToken ct) => { await s.RestoreAsync(id, ct); return TypedResults.NoContent(); });
        c.MapGet("/{id:guid}/statement", async (Guid id, DateOnly? from, DateOnly? to, CustomerService s, CancellationToken ct) =>
            TypedResults.Ok(await s.StatementAsync(id, from, to, ct)));
        c.MapGet("/{id:guid}/credit", async (Guid id, CustomerService s, CancellationToken ct) => TypedResults.Ok(await s.CreditAsync(id, ct)));
        c.MapPost("/{id:guid}/telegram-invite", async (Guid id, NotificationService s, CancellationToken ct) => TypedResults.Ok(await s.CreateInviteAsync(id, ct)));
        c.MapPost("/{id:guid}/reminders", async (Guid id, NotificationService s, CancellationToken ct) => { await s.SendReminderAsync(id, ct); return TypedResults.Accepted((string?)null); });

        var o = api.MapGroup("/operations").WithTags("Operations");
        o.MapGet("/", async ([AsParameters] OperationQuery q, LedgerService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(new OperationFilter(q.From, q.To, q.Type, q.CustomerId, q.SupplierId, q.MoneyAccountId, q.CreatedBy, q.Page ?? 1, q.PageSize ?? 50), ct)));
        o.MapGet("/{id:guid}", async (Guid id, LedgerService s, CancellationToken ct) => TypedResults.Ok(await s.GetAsync(id, ct)));
        o.MapPost("/", async (CreateOperationRequest r, HttpRequest http, LedgerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.CreateOperationAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Operation.Id}"));
        o.MapPost("/{id:guid}/reverse", async (Guid id, ReverseOperationRequest r, HttpRequest http, LedgerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.ReverseAsync(id, r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Operation.Id}"));
        o.MapPost("/cash", async (CashMovementRequest r, HttpRequest http, LedgerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.CashMovementAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Id}"));
        o.MapPost("/transfers", async (TransferRequest r, HttpRequest http, LedgerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.TransferAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Id}"));
        o.MapPost("/expenses", async (ExpenseRequest r, HttpRequest http, LedgerService s, CancellationToken ct) =>
            Http.CreatedOrOk(await s.ExpenseAsync(r, http.IdempotencyKey(), ct), x => $"/api/v1/operations/{x.Id}"));

        var n = api.MapGroup("/notifications").WithTags("Notifications");
        n.MapGet("/", async (string? status, int? page, int? pageSize, NotificationService s, CancellationToken ct) =>
            TypedResults.Ok(await s.ListAsync(status, page ?? 1, pageSize ?? 50, ct)));
        n.MapPost("/{id:guid}/retry", async (Guid id, NotificationService s, CancellationToken ct) => { await s.RetryAsync(id, ct); return TypedResults.NoContent(); });
        return api;
    }
}

public sealed record OperationQuery(DateOnly? From, DateOnly? To, string? Type, Guid? CustomerId, Guid? SupplierId, Guid? MoneyAccountId, Guid? CreatedBy, int? Page, int? PageSize);
