using HisobNavo.Application.Abstractions;
using HisobNavo.Application.Assistant;
using HisobNavo.Application.Billing;
using HisobNavo.Application.Support;
using HisobNavo.Application.Partner;
using HisobNavo.Application.Data;
using HisobNavo.Application.Identity;
using HisobNavo.Application.Inventory;
using HisobNavo.Application.Ledger;
using HisobNavo.Application.Notifications;
using HisobNavo.Application.Purchasing;
using HisobNavo.Application.Reports;
using HisobNavo.Application.Sales;
using HisobNavo.Application.Shops;
using HisobNavo.Application.Sync;
using HisobNavo.Domain.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace HisobNavo.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
        services.AddScoped<CurrentUser>();
        services.AddScoped<ICurrentUser>(sp => sp.GetRequiredService<CurrentUser>());

        services.AddScoped<OperationContextFactory>();
        services.AddScoped<NotificationComposer>();

        services.AddScoped<AuthService>();
        services.AddScoped<ShopService>();
        services.AddScoped<CustomerService>();
        services.AddScoped<LedgerService>();
        services.AddScoped<NotificationService>();
        services.AddScoped<OutboxDispatcher>();
        services.AddScoped<TelegramBotService>();
        services.AddScoped<SalesService>();
        services.AddScoped<ShiftService>();
        services.AddScoped<CatalogService>();
        services.AddScoped<InventoryService>();
        services.AddScoped<SupplierService>();
        services.AddScoped<ReportService>();
        services.AddScoped<ReconciliationService>();
        services.AddScoped<AssistantService>();
        services.AddScoped<BillingService>();
        services.AddScoped<SupportService>();
        services.AddScoped<PartnerKeyService>();
        services.AddScoped<PartnerQueryService>();
        services.AddScoped<SyncService>();
        services.AddScoped<ImportExportService>();
        return services;
    }
}
