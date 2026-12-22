using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HisobNavo.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CustomerCreationKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_customers_shop_id_phone",
                table: "customers");

            migrationBuilder.AddColumn<Guid>(
                name: "creation_key",
                table: "customers",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_customers_shop_id_creation_key",
                table: "customers",
                columns: new[] { "shop_id", "creation_key" },
                unique: true,
                filter: "creation_key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_customers_shop_id_phone",
                table: "customers",
                columns: new[] { "shop_id", "phone" },
                unique: true,
                filter: "phone IS NOT NULL AND NOT is_archived");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_customers_shop_id_creation_key",
                table: "customers");

            migrationBuilder.DropIndex(
                name: "ix_customers_shop_id_phone",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "creation_key",
                table: "customers");

            migrationBuilder.CreateIndex(
                name: "ix_customers_shop_id_phone",
                table: "customers",
                columns: new[] { "shop_id", "phone" },
                unique: true,
                filter: "phone IS NOT NULL");
        }
    }
}
