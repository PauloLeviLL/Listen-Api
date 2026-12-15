using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

[DbContext(typeof(ListenDbContext))]
[Migration("20261214140000_AddPublicPlaylists")]
public partial class AddPublicPlaylists : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsPublic",
            table: "Playlists",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateIndex(
            name: "IX_Playlists_UserId_IsPublic_UpdatedAtUtc",
            table: "Playlists",
            columns: new[] { "UserId", "IsPublic", "UpdatedAtUtc" });
        migrationBuilder.CreateIndex(
            name: "IX_TrackReferences_UserId_CreatedAtUtc",
            table: "TrackReferences",
            columns: new[] { "UserId", "CreatedAtUtc" });
        migrationBuilder.CreateIndex(
            name: "IX_UserTrackSignals_UserId_PlayCount",
            table: "UserTrackSignals",
            columns: new[] { "UserId", "PlayCount" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_Playlists_UserId_IsPublic_UpdatedAtUtc", table: "Playlists");
        migrationBuilder.DropIndex(name: "IX_TrackReferences_UserId_CreatedAtUtc", table: "TrackReferences");
        migrationBuilder.DropIndex(name: "IX_UserTrackSignals_UserId_PlayCount", table: "UserTrackSignals");
        migrationBuilder.DropColumn(name: "IsPublic", table: "Playlists");
    }
}
