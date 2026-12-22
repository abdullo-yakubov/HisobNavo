---
name: add-migration
description: Add or verify an EF Core migration for HisobNavo after changing entities or ModelConfiguration. Use whenever a Domain entity, DbSet or EF configuration changes.
---

# Add an EF Core migration

Migrations live in `src/HisobNavo.Infrastructure/Persistence/Migrations` and are generated. Never hand-edit them or `AppDbContextModelSnapshot.cs` (a PreToolUse hook blocks it).

1. Change the model: the entity in `src/HisobNavo.Domain`, configuration in `src/HisobNavo.Infrastructure/Persistence/ModelConfiguration.cs`, and the `DbSet` in `AppDbContext` + `IAppDbContext`.
   - Money: `numeric(14,2)`. Tenant entities: a `ShopId` column + global query filter. Concurrency: `xmin` for mutable aggregates.
2. Stop any running API (it locks DLLs), then build: `dotnet build HisobNavo.slnx -v q -nologo`.
3. Generate (the global dotnet-ef may target an older runtime, hence roll-forward):
   ```bash
   DOTNET_ROLL_FORWARD=LatestMajor dotnet ef migrations add <PascalCaseName> \
     -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api -o Persistence/Migrations
   ```
4. Review the generated `Up`/`Down`: no unintended drops, renames generated as drop+add, or data loss. Add a data backfill via `migrationBuilder.Sql` only as idempotent SQL with literal values, and ask the user if data could be lost.
5. Verify there is nothing pending:
   ```bash
   DOTNET_ROLL_FORWARD=LatestMajor dotnet ef migrations has-pending-model-changes -p src/HisobNavo.Infrastructure -s src/HisobNavo.Api
   ```
6. Run integration tests (they apply all migrations to a fresh Testcontainers PostgreSQL): `dotnet test tests/HisobNavo.Api.IntegrationTests`.

Never run `dotnet ef database drop` or `database update` against a database you did not create.
