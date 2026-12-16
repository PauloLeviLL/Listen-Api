using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using Listen.Api.Endpoints;
using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Infrastructure.Security;
using Listen.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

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
    public async Task OwnPublicProfileResolvesTheAuthenticatedUserIdWithoutReturningPrivateFields()
    {
        await using var db = NewDb();
        var user = NewUser("owner_01", "Owner Name");
        user.PasswordHash = "private-hash";
        user.GoogleSubjectId = "private-google-subject";
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var profile = await new UserDirectoryService(db).GetByIdAsync(user.Id, CancellationToken.None);
        var json = JsonSerializer.Serialize(profile);

        Assert.Equal(user.Username, profile!.Username);
        Assert.Equal(user.Name, profile.DisplayName);
        Assert.DoesNotContain("email", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("googleSubjectId", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await new UserDirectoryService(db).GetByIdAsync(Guid.NewGuid(), CancellationToken.None));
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
        var jwtConfiguration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:JwtSecret"] = "test-secret-that-is-at-least-thirty-two-characters"
            })
            .Build();
        var jwtConfig = JwtConfiguration.LoadAndValidate(jwtConfiguration);
        builder.Services.AddDbContext<ListenDbContext>(options => options.UseInMemoryDatabase(databaseName));
        builder.Services.AddScoped<UserDirectoryService>();
        builder.Services.AddScoped<UserFollowService>();
        builder.Services.AddScoped<PublicProfileContentService>();
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                ValidIssuer = jwtConfig.Issuer,
                ValidAudience = jwtConfig.Audience,
                IssuerSigningKey = jwtConfig.SigningKey
            };
        });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapUserEndpoints();

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ListenDbContext>();
            var publicUser = NewUser("public_01", "Public Name");
            var followerUser = NewUser("follower_01", "Follower Name");
            db.Users.AddRange(publicUser, followerUser);
            db.UserTrackSignals.AddRange(Enumerable.Range(1, 7).Select(index => new UserTrackSignal
            {
                UserId = publicUser.Id,
                Provider = "youtube",
                ExternalId = $"popular-{index:00}",
                Title = $"Popular {index}",
                Artist = "Artist",
                Album = "Album",
                DurationSeconds = 180,
                PlayCount = 8 - index
            }));
            db.TrackReferences.Add(new TrackReference
            {
                UserId = publicUser.Id,
                Provider = "youtube",
                ExternalId = "public-like-1",
                Title = "Public Like",
                Artist = "Artist",
                Album = "Album",
                DurationSeconds = 180
            });
            await db.SaveChangesAsync();
        }

        var userEndpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText?.StartsWith("/api/users", StringComparison.Ordinal) == true)
            .ToList();
        var protectedGetRoutes = new HashSet<string>(StringComparer.Ordinal)
        {
            "/api/users/me",
            "/api/users/{username}/follow"
        };
        Assert.All(userEndpoints.Where(endpoint =>
                endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("GET") &&
                !protectedGetRoutes.Contains(endpoint.RoutePattern.RawText!)),
            endpoint => Assert.Empty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()));
        Assert.All(userEndpoints.Where(endpoint =>
                endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("GET") &&
                protectedGetRoutes.Contains(endpoint.RoutePattern.RawText!)),
            endpoint => Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()));
        Assert.All(userEndpoints.Where(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Any(method => method is "POST" or "DELETE")),
            endpoint => Assert.NotEmpty(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()));
        var socialEndpoint = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .Single(endpoint => endpoint.RoutePattern.RawText == "/api/social/tracks/{provider}/{externalId}/followed-likers");
        Assert.NotEmpty(socialEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>());

        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            var searchResponse = await client.GetAsync("/api/users/search?q=PUBLIC");
            var shortQueryResponse = await client.GetAsync("/api/users/search?q=x");
            var profileResponse = await client.GetAsync("/api/users/PUBLIC_01");
            var followersResponse = await client.GetAsync("/api/users/PUBLIC_01/followers");
            var followingResponse = await client.GetAsync("/api/users/PUBLIC_01/following");
            var topTracksResponse = await client.GetAsync("/api/users/PUBLIC_01/top-tracks?limit=5");
            var profileLikesResponse = await client.GetAsync("/api/users/PUBLIC_01/likes?offset=0&limit=1");
            var profilePlaylistsResponse = await client.GetAsync("/api/users/PUBLIC_01/playlists");
            var missingResponse = await client.GetAsync("/api/users/missing_01");
            var unauthenticatedOwnProfileResponse = await client.GetAsync("/api/users/me");
            var unauthenticatedFollowStatusResponse = await client.GetAsync("/api/users/PUBLIC_01/follow");
            var unauthenticatedFollowResponse = await client.PostAsync("/api/users/PUBLIC_01/follow", null);
            var unauthenticatedSocialResponse = await client.GetAsync("/api/social/tracks/youtube/track-1/followed-likers");
            var profileJson = await profileResponse.Content.ReadAsStringAsync();
            using var topTracksJson = JsonDocument.Parse(await topTracksResponse.Content.ReadAsStringAsync());
            using var publicLikesJson = JsonDocument.Parse(await profileLikesResponse.Content.ReadAsStringAsync());

            Assert.Equal(System.Net.HttpStatusCode.OK, searchResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, shortQueryResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, profileResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, followersResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, followingResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, topTracksResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, profileLikesResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, profilePlaylistsResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, missingResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthenticatedFollowResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthenticatedSocialResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthenticatedOwnProfileResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, unauthenticatedFollowStatusResponse.StatusCode);
            Assert.Equal(5, topTracksJson.RootElement.GetProperty("items").GetArrayLength());
            Assert.Equal(5, topTracksJson.RootElement.GetProperty("limit").GetInt32());
            Assert.Equal(1, publicLikesJson.RootElement.GetProperty("items").GetArrayLength());
            Assert.Equal("public-like-1", publicLikesJson.RootElement.GetProperty("items")[0].GetProperty("externalId").GetString());
            Assert.Contains("public_01", profileJson, StringComparison.Ordinal);
            Assert.Contains("Public Name", profileJson, StringComparison.Ordinal);
            Assert.DoesNotContain("email", profileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", profileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("googleSubjectId", profileJson, StringComparison.OrdinalIgnoreCase);

            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                CreateTestToken(userId: await FindUserIdAsync(databaseName, "follower_01"), jwtConfig));
            var ownProfileResponse = await client.GetAsync("/api/users/me");
            var ownProfileJson = await ownProfileResponse.Content.ReadAsStringAsync();
            using var ownProfileDocument = JsonDocument.Parse(ownProfileJson);
            Assert.Equal(System.Net.HttpStatusCode.OK, ownProfileResponse.StatusCode);
            Assert.Equal("follower_01", ownProfileDocument.RootElement.GetProperty("username").GetString());
            Assert.DoesNotContain("email", ownProfileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("password", ownProfileJson, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("googleSubjectId", ownProfileJson, StringComparison.OrdinalIgnoreCase);

            var initialFollowStatusResponse = await client.GetAsync("/api/users/PUBLIC_01/follow");
            using var initialFollowStatus = JsonDocument.Parse(await initialFollowStatusResponse.Content.ReadAsStringAsync());
            Assert.Equal(System.Net.HttpStatusCode.OK, initialFollowStatusResponse.StatusCode);
            Assert.False(initialFollowStatus.RootElement.GetProperty("isFollowing").GetBoolean());

            var followResponse = await client.PostAsync("/api/users/PUBLIC_01/follow", null);
            using var socialResponse = await client.GetAsync("/api/social/tracks/youtube/track-1/followed-likers");
            var socialJson = await socialResponse.Content.ReadAsStringAsync();
            var duplicateFollowResponse = await client.PostAsync("/api/users/public_01/follow", null);
            var followedProfileResponse = await client.GetAsync("/api/users/public_01");
            var followedProfileJson = await followedProfileResponse.Content.ReadAsStringAsync();
            var followedStatusResponse = await client.GetAsync("/api/users/public_01/follow");
            using var followedStatus = JsonDocument.Parse(await followedStatusResponse.Content.ReadAsStringAsync());
            var selfFollowResponse = await client.PostAsync("/api/users/follower_01/follow", null);
            var unknownFollowResponse = await client.PostAsync("/api/users/missing_01/follow", null);
            var unfollowResponse = await client.DeleteAsync("/api/users/public_01/follow");
            var repeatedUnfollowResponse = await client.DeleteAsync("/api/users/public_01/follow");
            var unfollowedStatusResponse = await client.GetAsync("/api/users/public_01/follow");
            using var unfollowedStatus = JsonDocument.Parse(await unfollowedStatusResponse.Content.ReadAsStringAsync());

            Assert.Equal(System.Net.HttpStatusCode.NoContent, followResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.OK, socialResponse.StatusCode);
            Assert.Contains("\"users\":[", socialJson, StringComparison.Ordinal);
            Assert.DoesNotContain("email", socialJson, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, duplicateFollowResponse.StatusCode);
            Assert.True(followedStatus.RootElement.GetProperty("isFollowing").GetBoolean());
            Assert.Contains("\"followersCount\":1", followedProfileJson, StringComparison.Ordinal);
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, selfFollowResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, unknownFollowResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, unfollowResponse.StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NoContent, repeatedUnfollowResponse.StatusCode);
            Assert.False(unfollowedStatus.RootElement.GetProperty("isFollowing").GetBoolean());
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

    private static string CreateTestToken(Guid userId, ValidatedJwtConfig jwtConfig)
    {
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(ClaimTypes.NameIdentifier, userId.ToString())
        };
        var token = new JwtSecurityToken(
            jwtConfig.Issuer,
            jwtConfig.Audience,
            claims,
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: jwtConfig.SigningCredentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<Guid> FindUserIdAsync(string databaseName, string username)
    {
        await using var db = new ListenDbContext(
            new DbContextOptionsBuilder<ListenDbContext>()
                .UseInMemoryDatabase(databaseName)
                .Options);
        return await db.Users.Where(user => user.Username == username).Select(user => user.Id).SingleAsync();
    }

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
