using HisobNavo.Application.Abstractions;
using HisobNavo.Infrastructure.Background;
using HisobNavo.Infrastructure.Excel;
using HisobNavo.Infrastructure.Persistence;
using HisobNavo.Infrastructure.Services;
using HisobNavo.Infrastructure.Telegram;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace HisobNavo.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, bool enableBackgroundJobs = true)
    {
        var connectionString = configuration.GetConnectionString("Default")
            ?? throw new InvalidOperationException("Connection string 'Default' is not configured (use environment variables or user-secrets).");

        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString, npgsql => npgsql.MigrationsHistoryTable("__ef_migrations_history")));
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());

        services.AddScoped<ILockService, LockService>();
        services.AddScoped<IDocumentNumberService, DocumentNumberService>();
        services.AddScoped<IAuditWriter, AuditWriter>();
        services.AddScoped<IFeatureGate, FeatureGate>();
        services.AddSingleton<IExcelService, ExcelService>();

        services.Configure<TelegramOptions>(configuration.GetSection(TelegramOptions.Section));
        services.AddHttpClient<TelegramClient>(c => c.Timeout = TimeSpan.FromSeconds(40));
        services.AddTransient<ITelegramClient>(sp => sp.GetRequiredService<TelegramClient>());

        if (enableBackgroundJobs)
        {
            services.AddHostedService<OutboxJob>();
            services.AddHostedService<ReconciliationJob>();
            services.AddHostedService<BillingExpiryJob>();
            services.AddHostedService<TelegramTransportJob>();
        }

        return services;
    }
}
