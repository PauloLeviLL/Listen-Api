using Listen.Api.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listen.Api.Migrations;

[DbContext(typeof(ListenDbContext))]
[Migration("20261227120000_AddCatalogArtistSearchNormalizedName")]
public partial class AddCatalogArtistSearchNormalizedName : Migration
{
    // Não faz backfill de dados em SQL: a normalização canônica depende de FormD,
    // remoção de marcas combinantes e regras Unicode que devem ser executadas pelo
    // mesmo helper C# usado pela aplicação. O backfill em lotes e o SET NOT NULL
    // para tabelas com registros existentes são garantidos no startup pelo
    // CatalogArtistSearchNormalizedNameBackfill. Em banco vazio, a coluna já sai
    // NOT NULL nesta migration.
    internal const string EnsureNotNullIfCompleteSql = """
        DO $$
        BEGIN
            IF NOT EXISTS (SELECT 1 FROM "CatalogArtists" WHERE "SearchNormalizedName" IS NULL) THEN
                ALTER TABLE "CatalogArtists" ALTER COLUMN "SearchNormalizedName" SET NOT NULL;
            END IF;
        END $$;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SearchNormalizedName",
            table: "CatalogArtists",
            type: "character varying(200)",
            maxLength: 200,
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_CatalogArtists_SearchNormalizedName",
            table: "CatalogArtists",
            column: "SearchNormalizedName");

        migrationBuilder.Sql(EnsureNotNullIfCompleteSql);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_CatalogArtists_SearchNormalizedName",
            table: "CatalogArtists");

        migrationBuilder.DropColumn(
            name: "SearchNormalizedName",
            table: "CatalogArtists");
    }
}
