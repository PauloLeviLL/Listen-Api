using System.Text.Json;
using Listen.Api.Endpoints;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Security;
using Listen.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Listen.Api.Tests;

public sealed class UserDirectoryTests
{
    [Theory]
    [InlineData("Paulo_77", "paulo_77")]
    [InlineData("MIXEDCase", "mixedcase")]
    public void NormalizesUsernamesToLowercase(string input, string expected) =>
        Assert.Equal(expected, UsernameRules.Normalize(input));

    [Fact]
    public void AcceptsThreeToFortyCharactersWithUnderscoresOnlyInTheMiddle()
    {
        var fortyCharacters = "a" + new string('_', 38) + "9";

        Assert.True(UsernameRules.IsValid("abc"));
        Assert.True(UsernameRules.IsValid("user_123"));
        Assert.Equal(40, fortyCharacters.Length);
        Assert.True(UsernameRules.IsValid(fortyCharacters));
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("a")]
    [InlineData("_abc")]
    [InlineData("abc_")]
    [InlineData("a bc")]
    [InlineData("ab-c")]
    [InlineData("café")]
    [InlineData("日本語")]
    public void RejectsInvalidLengthsAndCharacters(string username) =>
        Assert.False(UsernameRules.IsValid(username));

    [Fact]
    public void RejectsFortyOneCharacters()
    {
        var fortyOneCharacters = "a" + new string('b', 39) + "9";

        Assert.Equal(41, fortyOneCharacters.Length);
        Assert.False(UsernameRules.IsValid(fortyOneCharacters));
    }

    [Fact]
    public void GeneratesDeterministicDistinctUsernamesForLegacyUsers()
    {
        var firstId = Guid.Parse("e7340f21-3df3-4da8-8000-000000000001");
        var secondId = Guid.Parse("e7340f21-3df3-4da8-8000-000000000002");

        var first = UsernameRules.ForUserId(firstId);
        var second = UsernameRules.ForUserId(secondId);

        Assert.Equal("user_e7340f213df34da88000000000000001", first);
        Assert.Equal(first, UsernameRules.ForUserId(firstId));
        Assert.NotEqual(first, second);
        Assert.True(UsernameRules.IsValid(first));
    }

    [Fact]
    public void UserModelEnforcesUniqueNormalizedUsernames()
    {
        using var db = NewDb();
        var entity = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(User))!;

        Assert.Contains(entity.GetIndexes(), index =>
            index.IsUnique && index.Properties.Single().Name == nameof(User.Username));
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_Users_Username_Normalized" &&
            constraint.Sql == "\"Username\" = lower(\"Username\") AND \"Username\" ~ '^[a-z0-9][a-z0-9_]{1,38}[a-z0-9]$'");
    }

    [Fact]
    public async Task RegistrationNormalizesAndUniquelyReservesUsername()
    {
        await using var db = NewDb();
        var service = NewAuthService(db);

        var first = await service.RegisterAsync(
            new RegisterRequest("Display Name", null, "one@example.com", "listen1", "listen1", "Mix_Name"),
            CancellationToken.None);
        var duplicate = await service.RegisterAsync(
            new RegisterRequest("Another Name", null, "two@example.com", "listen2", "listen2", "MIX_NAME"),
            CancellationToken.None);

        Assert.Null(first.Error);
        Assert.Equal("mix_name", first.Response!.User.Username);
        Assert.NotNull(duplicate.Error);
        Assert.Equal(1, await db.Users.CountAsync());
    }

    [Fact]
    public async Task RegistrationWithoutUsernameRemainsCompatibleAndReturnsGeneratedIdentity()
    {
        await using var db = NewDb();
        var service = NewAuthService(db);

        var result = await service.RegisterAsync(
            new RegisterRequest("Legacy Client", null, "legacy@example.com", "listen1", "listen1"),
            CancellationToken.None);
        var login = await service.LoginAsync(
            new LoginRequest("LEGACY@example.com", "listen1"),
            CancellationToken.None);

        Assert.Null(result.Error);
        Assert.NotEmpty(result.Response!.AccessToken);
        Assert.Equal(UsernameRules.ForUserId(result.Response.User.Id), result.Response.User.Username);
        Assert.Equal("legacy@example.com", result.Response.User.Email);
        Assert.Equal("Legacy Client", result.Response.User.DisplayName);
        Assert.Null(login.Error);
        Assert.Equal(result.Response.User.Username, login.Response!.User.Username);
    }

    [Fact]
    public async Task SearchMatchesUsernameAndDisplayNameWithoutCaseSensitivityAndCapsLimit()
    {
        await using var db = NewDb();
        db.Users.AddRange(
            NewUser("anna_01", "Anna Silva"),
            NewUser("anna_02", "Annalise Souza"),
            NewUser("other_01", "Anna Reis"),
            NewUser("bruno_01", "Bruno Lima"));
        await db.SaveChangesAsync();
        var directory = new UserDirectoryService(db);

        var usernameMatches = await directory.SearchAsync("ANNA_", 0, 1000, CancellationToken.None);
        var nameMatches = await directory.SearchAsync("aNnA", 0, 10, CancellationToken.None);

        Assert.Equal(UserDirectoryService.MaximumLimit, usernameMatches!.Limit);
        Assert.Equal(2, usernameMatches.Users.Count);
        Assert.Equal(3, nameMatches!.Users.Count);
        Assert.Equal(nameMatches.Users.OrderBy(user => user.Username).Select(user => user.Username),
            nameMatches.Users.Select(user => user.Username));
    }

    [Fact]
    public async Task PublicProfileResolvesUsernameWithoutCaseAndReturnsNotFoundForUnknownUser()
    {
        await using var db = NewDb();
        db.Users.Add(NewUser("public_01", "Public Name", "https://example.test/avatar.png"));
        await db.SaveChangesAsync();
        var directory = new UserDirectoryService(db);

        var profile = await directory.GetByUsernameAsync("PUBLIC_01", CancellationToken.None);
        var missing = await directory.GetByUsernameAsync("unknown_01", CancellationToken.None);

        Assert.Equal("public_01", profile!.Username);
        Assert.Equal("Public Name", profile.DisplayName);
        Assert.Equal("https://example.test/avatar.png", profile.AvatarUrl);
        Assert.Equal(0, profile.FollowersCount);
        Assert.Equal(0, profile.FollowingCount);
        Assert.Null(missing);
    }

    [Fact]
    public void PublicDtoContainsNoAuthenticationOrPrivateFields()
    {
        var json = JsonSerializer.Serialize(new PublicUserResponse("public_01", "Public Name", null, 0, 0));

        Assert.Contains("username", json, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("displayName", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("googleSubjectId", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("session", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublicSearchAndProfileRoutesReturnOnlyPublicDataWithoutAuthentication()
    {
        var databaseName = Guid.NewGuid().ToString();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddDbContext<ListenDbContext>(options => options.UseInMemoryDatabase(databaseName));
        builder.Services.AddScoped<UserDirectoryService>();
        await using var app = builder.Build();
        app.MapUserEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ListenDbContext>();
            db.Users.Add(NewUser("public_01", "Public Name"));
            await db.SaveChangesAsync();
        }

        Assert.All(((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.DisplayName?.Contains("api/users", StringComparison.OrdinalIgnoreCase) == true),
            endpoint => Assert.Empty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()));

        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            var searchResponse = await client.GetAsync("/api/users/search?q=PUBLIC");
            var shortQueryResponse = await client.GetAsync("/api/users/search?q=x");
            var profileResponse = await client.GetAsync("/api/users/PUBLIC_01");
            var missingResponse = await client.GetAsync("/api/users/missing_01");
            var profileJson = await profileResponse.Content.ReadAsStringAsync();

            Assert.Equal(System.Net.HttpStatusCode.OK, searchResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, shortQueryResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, profileResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missingResponse.StatusCode);
            Assert.Contains("public_01", profileJson, StringComparison.Ordinal);
            Assert.Contains("Public Name", profileJson, StringComparison.Ordinal);
            Assert.DoesNotContain("email", profileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", profileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("googleSubjectId", profileJson, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static User NewUser(string username, string name, string? avatarUrl = null) => new()
    {
        Username = username,
        Name = name,
        Email = $"{username}@example.com",
        AvatarUrl = avatarUrl
    };

    private static AuthService NewAuthService(ListenDbContext db)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:JwtSecret"] = "test-secret-that-is-at-least-thirty-two-characters"
            })
            .Build();
        return new AuthService(db, configuration, JwtConfiguration.LoadAndValidate(configuration));
    }
}
