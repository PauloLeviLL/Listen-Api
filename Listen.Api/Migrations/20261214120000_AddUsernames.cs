using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

[DbContext(typeof(ListenDbContext))]
[Migration("20261214120000_AddUsernames")]
public partial class AddUsernames : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "Username",
            table: "Users",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.Sql(
            "UPDATE \"Users\" SET \"Username\" = 'user_' || replace(lower(\"Id\"::text), '-', '') WHERE \"Username\" IS NULL;");

        migrationBuilder.AlterColumn<string>(
            name: "Username",
            table: "Users",
            type: "character varying(40)",
            maxLength: 40,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(40)",
            oldMaxLength: 40,
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_Username",
            table: "Users",
            column: "Username",
            unique: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_Users_Username_Normalized",
            table: "Users",
            sql: "\"Username\" = lower(\"Username\") AND \"Username\" ~ '^[a-z0-9][a-z0-9_]{1,38}[a-z0-9]$'");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_Users_Username_Normalized",
            table: "Users");

        migrationBuilder.DropIndex(
            name: "IX_Users_Username",
            table: "Users");

        migrationBuilder.DropColumn(
            name: "Username",
            table: "Users");
    }
}
