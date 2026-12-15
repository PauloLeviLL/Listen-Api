using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

[DbContext(typeof(ListenDbContext))]
[Migration("20261214130000_AddUserFollows")]
public partial class AddUserFollows : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "UserFollows",
            columns: table => new
            {
                FollowerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                FollowedUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserFollows", x => new { x.FollowerUserId, x.FollowedUserId });
                table.CheckConstraint(
                    "CK_UserFollows_NoSelfFollow",
                    "\"FollowerUserId\" <> \"FollowedUserId\"");
                table.ForeignKey(
                    name: "FK_UserFollows_Users_FollowedUserId",
                    column: x => x.FollowedUserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_UserFollows_Users_FollowerUserId",
                    column: x => x.FollowerUserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_UserFollows_FollowedUserId_FollowerUserId",
            table: "UserFollows",
            columns: new[] { "FollowedUserId", "FollowerUserId" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "UserFollows");
}
