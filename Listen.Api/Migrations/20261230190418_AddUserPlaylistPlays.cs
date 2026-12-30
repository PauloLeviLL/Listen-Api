using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Listen.Api.Migrations;

/// <inheritdoc />
public partial class _20261230190418_AddUserPlaylistPlays : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserPlaylistPlays",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                PlaylistId = table.Column<Guid>(type: "uuid", nullable: false),
                LastPlayedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserPlaylistPlays", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserPlaylistPlays_Playlists_PlaylistId",
                    column: x => x.PlaylistId,
                    principalTable: "Playlists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserPlaylistPlays_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserPlaylistPlays_PlaylistId",
            table: "UserPlaylistPlays",
            column: "PlaylistId");

        migrationBuilder.CreateIndex(
            name: "IX_UserPlaylistPlays_UserId_LastPlayedAtUtc",
            table: "UserPlaylistPlays",
            columns: new[] { "UserId", "LastPlayedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_UserPlaylistPlays_UserId_PlaylistId",
            table: "UserPlaylistPlays",
            columns: new[] { "UserId", "PlaylistId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "UserPlaylistPlays");
    }
}
