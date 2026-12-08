using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

/// <inheritdoc />
public partial class _20261208225535_AddCatalogSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CatalogArtists",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                NormalizedName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                OfficialChannelId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                AvatarUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                BannerUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                Verified = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogArtists", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "CatalogAlbums",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ArtistId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                NormalizedTitle = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                CoverUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogAlbums", x => x.Id);
                table.ForeignKey(
                    name: "FK_CatalogAlbums_CatalogArtists_ArtistId",
                    column: x => x.ArtistId,
                    principalTable: "CatalogArtists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "CatalogTrackItems",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ArtistId = table.Column<Guid>(type: "uuid", nullable: false),
                AlbumId = table.Column<Guid>(type: "uuid", nullable: true),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                CanonicalKey = table.Column<string>(type: "character varying(350)", maxLength: 350, nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                CoverUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogTrackItems", x => x.Id);
                table.ForeignKey(
                    name: "FK_CatalogTrackItems_CatalogAlbums_AlbumId",
                    column: x => x.AlbumId,
                    principalTable: "CatalogAlbums",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
                table.ForeignKey(
                    name: "FK_CatalogTrackItems_CatalogArtists_ArtistId",
                    column: x => x.ArtistId,
                    principalTable: "CatalogArtists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "CatalogTrackSources",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                TrackId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ProviderTrackId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ChannelId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                ChannelTitle = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                TrustLevel = table.Column<int>(type: "integer", nullable: false),
                AuthenticityScore = table.Column<int>(type: "integer", nullable: false),
                PopularityScore = table.Column<double>(type: "double precision", nullable: false),
                LastVerifiedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CatalogTrackSources", x => x.Id);
                table.ForeignKey(
                    name: "FK_CatalogTrackSources_CatalogTrackItems_TrackId",
                    column: x => x.TrackId,
                    principalTable: "CatalogTrackItems",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CatalogAlbums_ArtistId_NormalizedTitle",
            table: "CatalogAlbums",
            columns: new[] { "ArtistId", "NormalizedTitle" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogArtists_NormalizedName",
            table: "CatalogArtists",
            column: "NormalizedName",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogTrackItems_AlbumId",
            table: "CatalogTrackItems",
            column: "AlbumId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogTrackItems_ArtistId",
            table: "CatalogTrackItems",
            column: "ArtistId");

        migrationBuilder.CreateIndex(
            name: "IX_CatalogTrackItems_CanonicalKey",
            table: "CatalogTrackItems",
            column: "CanonicalKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogTrackSources_Provider_ProviderTrackId",
            table: "CatalogTrackSources",
            columns: new[] { "Provider", "ProviderTrackId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogTrackSources_TrackId_TrustLevel_AuthenticityScore",
            table: "CatalogTrackSources",
            columns: new[] { "TrackId", "TrustLevel", "AuthenticityScore" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "CatalogTrackSources");

        migrationBuilder.DropTable(
            name: "CatalogTrackItems");

        migrationBuilder.DropTable(
            name: "CatalogAlbums");

        migrationBuilder.DropTable(
            name: "CatalogArtists");
    }
}
