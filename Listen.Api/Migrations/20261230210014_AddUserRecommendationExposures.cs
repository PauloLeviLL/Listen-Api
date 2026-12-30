using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Listen.Api.Migrations;

/// <inheritdoc />
public partial class _20261230210014_AddUserRecommendationExposures : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserRecommendationExposures",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ShelfId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ShownCount = table.Column<int>(type: "integer", nullable: false),
                LastShownAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LastClickedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                LastPlayedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserRecommendationExposures", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserRecommendationExposures_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserRecommendationExposures_UserId_LastShownAtUtc",
            table: "UserRecommendationExposures",
            columns: new[] { "UserId", "LastShownAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_UserRecommendationExposures_UserId_Provider_ExternalId_Shel~",
            table: "UserRecommendationExposures",
            columns: new[] { "UserId", "Provider", "ExternalId", "ShelfId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "UserRecommendationExposures");
    }
}
