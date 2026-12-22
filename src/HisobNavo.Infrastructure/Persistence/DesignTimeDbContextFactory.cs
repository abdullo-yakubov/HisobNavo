using HisobNavo.Application.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace HisobNavo.Infrastructure.Persistence;

/// <summary>Used only by `dotnet ef` to build the model for migrations. No database connection is opened.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    public AppDbContext CreateDbContext(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("HISOBNAVO_DESIGN_CONNECTION") ?? "Host=localhost;Database=hisobnavo_design";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connection, o => o.MigrationsHistoryTable("__ef_migrations_history"))
            .Options;
        var current = new CurrentUser();
        current.SetSystem();
        return new AppDbContext(options, current);
    }
}
