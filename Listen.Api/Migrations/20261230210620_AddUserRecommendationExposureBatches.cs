using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Listen.Api.Migrations;

/// <inheritdoc />
public partial class _20261230210620_AddUserRecommendationExposureBatches : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserRecommendationExposureBatches",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                BatchId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ShelfId = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                PayloadHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                ProcessedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserRecommendationExposureBatches", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserRecommendationExposureBatches_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserRecommendationExposureBatches_ProcessedAtUtc",
            table: "UserRecommendationExposureBatches",
            column: "ProcessedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_UserRecommendationExposureBatches_UserId_BatchId",
            table: "UserRecommendationExposureBatches",
            columns: new[] { "UserId", "BatchId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "UserRecommendationExposureBatches");
    }
}
