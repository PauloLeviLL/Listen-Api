using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

[DbContext(typeof(ListenDbContext))]
[Migration("20261213190000_AddMusicBrainzArtistMbid")]
public partial class AddMusicBrainzArtistMbid : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(
            name: "MusicBrainzArtistMbid",
            table: "CatalogArtists",
            type: "character varying(36)",
            maxLength: 36,
            nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(
            name: "MusicBrainzArtistMbid",
            table: "CatalogArtists");
}
