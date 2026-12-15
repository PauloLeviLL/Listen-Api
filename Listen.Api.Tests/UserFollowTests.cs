using Listen.Api.Contracts;
using Listen.Api.Domain;
using Listen.Api.Infrastructure.Persistence;
using Listen.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Listen.Api.Tests;

public sealed class UserFollowTests
{
    [Fact]
    public async Task FollowsUserOnceAndTreatsDuplicateRequestAsIdempotent()
    {
        await using var db = NewDb();
        var follower = NewUser("follower_01");
        var followed = NewUser("followed_01");
        db.Users.AddRange(follower, followed);
        await db.SaveChangesAsync();
        var service = new UserFollowService(db);

        var first = await service.FollowAsync(follower.Id, "FOLLOWED_01", CancellationToken.None);
        var duplicate = await service.FollowAsync(follower.Id, "followed_01", CancellationToken.None);

        Assert.Equal(UserFollowResult.Updated, first);
        Assert.Equal(UserFollowResult.AlreadyInRequestedState, duplicate);
        Assert.Equal(1, await db.UserFollows.CountAsync());
    }

    [Fact]
    public async Task RejectsSelfFollowAndUnknownTarget()
    {
        await using var db = NewDb();
        var user = NewUser("person_01");
        db.Users.Add(user);
        await db.SaveChangesAsync();
        var service = new UserFollowService(db);

        Assert.Equal(UserFollowResult.CannotFollowSelf,
            await service.FollowAsync(user.Id, "PERSON_01", CancellationToken.None));
        Assert.Equal(UserFollowResult.TargetNotFound,
            await service.FollowAsync(user.Id, "missing_01", CancellationToken.None));
        Assert.Empty(await db.UserFollows.ToListAsync());
    }

    [Fact]
    public async Task UnfollowRemovesOnlyTheCurrentUsersRelationshipAndIsIdempotent()
    {
        await using var db = NewDb();
        var alice = NewUser("alice_01");
        var bob = NewUser("bob_0001");
        var carol = NewUser("carol_01");
        db.Users.AddRange(alice, bob, carol);
        db.UserFollows.AddRange(
            new UserFollow { FollowerUserId = alice.Id, FollowedUserId = bob.Id },
            new UserFollow { FollowerUserId = carol.Id, FollowedUserId = bob.Id });
        await db.SaveChangesAsync();
        var service = new UserFollowService(db);

        var result = await service.UnfollowAsync(alice.Id, "bob_0001", CancellationToken.None);
        var repeated = await service.UnfollowAsync(alice.Id, "bob_0001", CancellationToken.None);

        Assert.Equal(UserFollowResult.Updated, result);
        Assert.Equal(UserFollowResult.AlreadyInRequestedState, repeated);
        Assert.Single(await db.UserFollows.ToListAsync());
        Assert.Equal(carol.Id, (await db.UserFollows.SingleAsync()).FollowerUserId);
    }

    [Fact]
    public async Task ListsFollowersAndFollowingWithStablePaginationAndRealProfileCounts()
    {
        await using var db = NewDb();
        var alice = NewUser("alice_01", "Alice");
        var bob = NewUser("bob_0001", "Bob");
        var carol = NewUser("carol_01", "Carol");
        var dave = NewUser("dave_001", "Dave");
        db.Users.AddRange(alice, bob, carol, dave);
        db.UserFollows.AddRange(
            new UserFollow { FollowerUserId = alice.Id, FollowedUserId = bob.Id },
            new UserFollow { FollowerUserId = dave.Id, FollowedUserId = bob.Id },
            new UserFollow { FollowerUserId = alice.Id, FollowedUserId = carol.Id },
            new UserFollow { FollowerUserId = bob.Id, FollowedUserId = alice.Id });
        await db.SaveChangesAsync();
        var followService = new UserFollowService(db);
        var directory = new UserDirectoryService(db);

        var followers = await followService.GetFollowersAsync("BOB_0001", 1, 1, CancellationToken.None);
        var following = await followService.GetFollowingAsync("alice_01", 0, 1000, CancellationToken.None);
        var profile = await directory.GetByUsernameAsync("bob_0001", CancellationToken.None);

        Assert.Equal(2, followers!.TotalCount);
        Assert.Collection(followers.Users, user => Assert.Equal("dave_001", user.Username));
        Assert.Equal(2, following!.TotalCount);
        Assert.Equal(UserFollowService.MaximumLimit, following.Limit);
        Assert.Equal(new[] { "bob_0001", "carol_01" }, following.Users.Select(user => user.Username));
        Assert.Equal(2, profile!.FollowersCount);
        Assert.Equal(1, profile.FollowingCount);
    }

    [Fact]
    public async Task UserDeletionCascadesFollowRelationships()
    {
        await using var db = NewDb();
        var alice = NewUser("alice_01");
        var bob = NewUser("bob_0001");
        var carol = NewUser("carol_01");
        db.Users.AddRange(alice, bob, carol);
        db.UserFollows.AddRange(
            new UserFollow { FollowerUserId = alice.Id, FollowedUserId = bob.Id },
            new UserFollow { FollowerUserId = bob.Id, FollowedUserId = carol.Id });
        await db.SaveChangesAsync();

        var trackedUser = await db.Users
            .Include(user => user.Following)
            .Include(user => user.Followers)
            .SingleAsync(user => user.Id == bob.Id);
        db.Users.Remove(trackedUser);
        await db.SaveChangesAsync();

        Assert.Empty(await db.UserFollows.ToListAsync());
    }

    [Fact]
    public void ModelUsesCompositeUniqueKeyAndCascadeForeignKeysForBothDirections()
    {
        using var db = NewDb();
        var model = db.GetService<IDesignTimeModel>().Model;
        var entity = model.FindEntityType(typeof(UserFollow))!;

        Assert.Equal(
            new[] { nameof(UserFollow.FollowerUserId), nameof(UserFollow.FollowedUserId) },
            entity.FindPrimaryKey()!.Properties.Select(property => property.Name));
        Assert.Contains(entity.GetIndexes(), index =>
            index.Properties.Select(property => property.Name)
                .SequenceEqual(new[] { nameof(UserFollow.FollowedUserId), nameof(UserFollow.FollowerUserId) }));
        Assert.Equal(2, entity.GetForeignKeys().Count(foreignKey =>
            foreignKey.DeleteBehavior == DeleteBehavior.Cascade &&
            foreignKey.PrincipalEntityType.ClrType == typeof(User)));
        Assert.Contains(entity.GetCheckConstraints(), constraint =>
            constraint.Name == "CK_UserFollows_NoSelfFollow");
    }

    private static ListenDbContext NewDb() => new(
        new DbContextOptionsBuilder<ListenDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    private static User NewUser(string username, string? name = null) => new()
    {
        Username = username,
        Name = name ?? username,
        Email = $"{username}@example.com"
    };
}
