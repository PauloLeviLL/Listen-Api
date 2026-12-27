using System.Reflection;
using Listen.Api.Migrations;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Listen.Api.Tests;

public sealed class ArtistNameNormalizerTests
{
    [Theory]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("  BEYONCÉ  ", "beyonce")]
    [InlineData("AC/DC", "ac dc")]
    [InlineData("Daft   Punk", "daft punk")]
    [InlineData("Mötley Crüe", "motley crue")]
    [InlineData("Sigur Rós", "sigur ros")]
    [InlineData("The-Weeknd", "the weeknd")]
    [InlineData("AC_DC!!", "ac dc")]
    public void NormalizeKey_AppliesCanonicalRules(string input, string expected)
    {
        Assert.Equal(expected, ArtistNameNormalizer.NormalizeKey(input));
    }

    [Theory]
    [InlineData("Mo\u0301tley Crue", "motley crue")]
    [InlineData("Hồ Ngọc Hà", "ho ngoc ha")]
    [InlineData("Ho\u0302\u0300 Ngo\u0323c Ha\u0300", "ho ngoc ha")]
    [InlineData("Ho Ngoc Ha", "ho ngoc ha")]
    [InlineData("Ḥồ Chí Minh", "ho chi minh")]
    [InlineData("Кино", "кино")]
    [InlineData("周杰倫", "周杰倫")]
    [InlineData("أحمد", "احمد")]
    [InlineData("١٢٣", "١٢٣")]
    [InlineData("Beyoncé 2", "beyonce 2")]
    [InlineData("Straße 2", "straße 2")]
    [InlineData("!!!", "")]
    [InlineData("Øya", "øya")]
    [InlineData("İstanbul", "istanbul")]
    public void NormalizeKey_HandlesDecomposedVietnameseExtendedUnicodeAndNonLatin(
        string input,
        string expected)
    {
        Assert.Equal(expected, ArtistNameNormalizer.NormalizeKey(input));
    }

    [Fact]
    public void NormalizeWhitespace_CollapsesOnlySpacesAndKeepsCaseAndPunctuation()
    {
        Assert.Equal("AC/DC Live", ArtistNameNormalizer.NormalizeWhitespace("  AC/DC   Live  "));
        Assert.Equal("Beyoncé", ArtistNameNormalizer.NormalizeWhitespace("  Beyoncé  "));
    }

    [Fact]
    public void Relevance_UsesExactPrefixContainsPhraseTokensAndFuzzyTiers()
    {
        Assert.Equal(1000, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Radiohead"));
        Assert.Equal(900, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead Tribute", "Radiohead"));
        Assert.Equal(800, CatalogRepositoryService.GetArtistSearchRelevance("The Radiohead Archive", "Radiohead"));
        Assert.Equal(750, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Radiohead Creep"));
        Assert.Equal(650, CatalogRepositoryService.GetArtistSearchRelevance("Creep Radiohead", "Radiohead Creep"));
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Radiohaed"));
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Radihead"));
    }

    [Fact]
    public void Relevance_RejectsFuzzyMatchesForShortNamesAndQueries()
    {
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Sade", "Sada"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("U2", "U3"));
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Adele", "Adell"));
    }

    [Fact]
    public void Relevance_EnforcesDistanceFirstLetterAndSimilarityBounds()
    {
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Coldplay", "Coldplax"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Coldplay", "Coldplxx"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Radeohezd"));
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Radioheadforever", "Radeohezdforever"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Radioheadforever", "Radeohezdforevex"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Radiohead", "Sadiohead"));
    }

    [Fact]
    public void Relevance_EvaluatesCompositeNamesConservativelyByToken()
    {
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("Arctic Monkeys", "Arctix Monkeys"));
        Assert.Equal(500, CatalogRepositoryService.GetArtistSearchRelevance("The Beatles", "The Beatlex"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Daft Punk", "Daft Punl"));
        Assert.Equal(0, CatalogRepositoryService.GetArtistSearchRelevance("Arctic Monkeys", "Arctix Monkeys Band"));
    }

    [Fact]
    public void Migration_UsesNullableColumnAndNonUniqueIndexWithoutLossySqlBackfill()
    {
        var migration = new AddCatalogArtistSearchNormalizedName();
        var upBuilder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        InvokeMigrationStep(migration, "Up", upBuilder);

        var addedColumn = Assert.Single(upBuilder.Operations.OfType<AddColumnOperation>(),
            operation => operation.Name == "SearchNormalizedName");
        Assert.True(addedColumn.IsNullable);
        Assert.Equal(200, addedColumn.MaxLength);

        Assert.Empty(upBuilder.Operations.OfType<AlterColumnOperation>());

        var sql = Assert.Single(upBuilder.Operations.OfType<SqlOperation>());
        Assert.Equal(AddCatalogArtistSearchNormalizedName.EnsureNotNullIfCompleteSql, sql.Sql);
        Assert.Contains("IF NOT EXISTS", sql.Sql, StringComparison.Ordinal);
        Assert.Contains("\"SearchNormalizedName\" IS NULL", sql.Sql, StringComparison.Ordinal);
        Assert.Contains("SET NOT NULL", sql.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("translate(", sql.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("regexp_replace", sql.Sql, StringComparison.Ordinal);
        Assert.DoesNotContain("UPDATE \"CatalogArtists\"", sql.Sql, StringComparison.Ordinal);

        var index = Assert.Single(upBuilder.Operations.OfType<CreateIndexOperation>());
        Assert.Equal("IX_CatalogArtists_SearchNormalizedName", index.Name);
        Assert.Equal("CatalogArtists", index.Table);
        Assert.False(index.IsUnique);
        Assert.Equal(new[] { "SearchNormalizedName" }, index.Columns);
        Assert.DoesNotContain(upBuilder.Operations.OfType<DropIndexOperation>(),
            operation => operation.Name == "IX_CatalogArtists_NormalizedName");

        var downBuilder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        InvokeMigrationStep(migration, "Down", downBuilder);
        Assert.Contains(downBuilder.Operations.OfType<DropIndexOperation>(),
            operation => operation.Name == "IX_CatalogArtists_SearchNormalizedName");
        var droppedColumn = Assert.Single(downBuilder.Operations.OfType<DropColumnOperation>());
        Assert.Equal("SearchNormalizedName", droppedColumn.Name);
    }

    private static void InvokeMigrationStep(AddCatalogArtistSearchNormalizedName migration, string methodName, MigrationBuilder builder)
    {
        var method = typeof(AddCatalogArtistSearchNormalizedName)
            .GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method.Invoke(migration, [builder]);
    }
}
