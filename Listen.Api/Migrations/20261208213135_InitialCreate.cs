using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Listen.Api.Migrations;

/// <inheritdoc />
public partial class _20261208213135_InitialCreate : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Users",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Email = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                PasswordHash = table.Column<string>(type: "text", nullable: true),
                GoogleSubjectId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                AvatarUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Users", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "PlaybackHistory",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Artist = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Album = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                ArtworkUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                PlayedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlaybackHistory", x => x.Id);
                table.ForeignKey(
                    name: "FK_PlaybackHistory_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Playlists",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Playlists", x => x.Id);
                table.ForeignKey(
                    name: "FK_Playlists_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "TrackReferences",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Artist = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Album = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                ArtworkUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_TrackReferences", x => x.Id);
                table.ForeignKey(
                    name: "FK_TrackReferences_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserPlaybackSessions",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                CurrentTrackJson = table.Column<string>(type: "text", nullable: true),
                PositionSeconds = table.Column<double>(type: "double precision", nullable: false),
                Shuffle = table.Column<bool>(type: "boolean", nullable: false),
                RepeatMode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                QueueJson = table.Column<string>(type: "text", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserPlaybackSessions", x => x.UserId);
                table.ForeignKey(
                    name: "FK_UserPlaybackSessions_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserSearchLogs",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Query = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                SearchCount = table.Column<int>(type: "integer", nullable: false),
                SearchedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserSearchLogs", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserSearchLogs_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "UserTrackSignals",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Artist = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Album = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                ArtworkUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                PlayCount = table.Column<int>(type: "integer", nullable: false),
                CompletedCount = table.Column<int>(type: "integer", nullable: false),
                EarlySkipCount = table.Column<int>(type: "integer", nullable: false),
                TotalListenedSeconds = table.Column<int>(type: "integer", nullable: false),
                IsLiked = table.Column<bool>(type: "boolean", nullable: false),
                PlaylistAddCount = table.Column<int>(type: "integer", nullable: false),
                LastInteractedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_UserTrackSignals", x => x.Id);
                table.ForeignKey(
                    name: "FK_UserTrackSignals_Users_UserId",
                    column: x => x.UserId,
                    principalTable: "Users",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PlaylistTracks",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                PlaylistId = table.Column<Guid>(type: "uuid", nullable: false),
                Position = table.Column<int>(type: "integer", nullable: false),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExternalId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                Title = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                Artist = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Album = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                DurationSeconds = table.Column<int>(type: "integer", nullable: false),
                ArtworkUrl = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                AddedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlaylistTracks", x => x.Id);
                table.ForeignKey(
                    name: "FK_PlaylistTracks_Playlists_PlaylistId",
                    column: x => x.PlaylistId,
                    principalTable: "Playlists",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PlaybackHistory_UserId_PlayedAtUtc",
            table: "PlaybackHistory",
            columns: new[] { "UserId", "PlayedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_PlaybackHistory_UserId_Provider_ExternalId",
            table: "PlaybackHistory",
            columns: new[] { "UserId", "Provider", "ExternalId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Playlists_UserId",
            table: "Playlists",
            column: "UserId");

        migrationBuilder.CreateIndex(
            name: "IX_PlaylistTracks_PlaylistId_Provider_ExternalId",
            table: "PlaylistTracks",
            columns: new[] { "PlaylistId", "Provider", "ExternalId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_TrackReferences_UserId_Provider_ExternalId",
            table: "TrackReferences",
            columns: new[] { "UserId", "Provider", "ExternalId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_Email",
            table: "Users",
            column: "Email",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Users_GoogleSubjectId",
            table: "Users",
            column: "GoogleSubjectId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserSearchLogs_UserId_Query",
            table: "UserSearchLogs",
            columns: new[] { "UserId", "Query" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_UserTrackSignals_UserId_LastInteractedAtUtc",
            table: "UserTrackSignals",
            columns: new[] { "UserId", "LastInteractedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_UserTrackSignals_UserId_Provider_ExternalId",
            table: "UserTrackSignals",
            columns: new[] { "UserId", "Provider", "ExternalId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PlaybackHistory");

        migrationBuilder.DropTable(
            name: "PlaylistTracks");

        migrationBuilder.DropTable(
            name: "TrackReferences");

        migrationBuilder.DropTable(
            name: "UserPlaybackSessions");

        migrationBuilder.DropTable(
            name: "UserSearchLogs");

        migrationBuilder.DropTable(
            name: "UserTrackSignals");

        migrationBuilder.DropTable(
            name: "Playlists");

        migrationBuilder.DropTable(
            name: "Users");
    }
}
