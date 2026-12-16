using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BTCPayServer.Plugins.Coinsnap.Tests;

/// <summary>Review finding #2: account events rotate only the stores they touch, never every merchant.</summary>
public class BindingRotationScopeTests
{
    private static readonly string[] Bound = ["store-A", "store-B", "store-C"];

    [Fact]
    public void RemovingStoreUserRotatesOnlyThatStore() =>
        Assert.Equal(["store-A"], CoinsnapBindingRotation.AffectedStoreIds(new StoreUserEvent.Removed("store-A", "user-1"), Bound));

    [Fact]
    public void UpdatingStoreUserRotatesOnlyThatStore() =>
        Assert.Equal(["store-B"], CoinsnapBindingRotation.AffectedStoreIds(new StoreUserEvent.Updated("store-B", "user-1", "role"), Bound));

    [Fact]
    public void UpdatingStoreRoleRotatesOnlyThatStore() =>
        Assert.Equal(["store-C"], CoinsnapBindingRotation.AffectedStoreIds(new StoreRoleEvent.Updated("store-C", "role"), Bound));

    /// <summary>Only a server admin can change a server-wide role, and it can affect every store.</summary>
    [Fact]
    public void ServerWideRoleChangeRotatesEveryBoundStore() =>
        Assert.Equal(Bound, CoinsnapBindingRotation.AffectedStoreIds(new StoreRoleEvent.Updated("", "role"), Bound));

    [Fact]
    public void DeletedUserEventRotatesNothingByItself() =>
        Assert.Empty(CoinsnapBindingRotation.AffectedStoreIds(new UserEvent.Deleted(new ApplicationUser()), Bound));

    [Fact]
    public void DisablingAUserRotatesOnlyThatUsersBoundStores()
    {
        var rotation = Rotation(new FakeUserStores { ["user-1"] = ["store-A", "store-unbound"] });

        var queued = rotation.OnUserDisabled(new UserEvent.DisabledChanged(new ApplicationUser { Id = "user-1" }, true));

        Assert.Equal(["store-A"], queued);
        Assert.Equal(["store-A"], CoinsnapBindingRotation.AffectedStoreIds(new CoinsnapBindingRotation.RotateStores(queued), Bound));
    }

    /// <summary>Any user can delete their own account; that must not touch stores they are not in.</summary>
    [Fact]
    public void DisablingAUserWithNoStoresRotatesNothing() =>
        Assert.Empty(Rotation(new FakeUserStores()).OnUserDisabled(
            new UserEvent.DisabledChanged(new ApplicationUser { Id = "self-registered" }, true)));

    [Fact]
    public void ReEnablingAUserRotatesNothing() =>
        Assert.Empty(Rotation(new FakeUserStores { ["user-1"] = ["store-A"] }).OnUserDisabled(
            new UserEvent.DisabledChanged(new ApplicationUser { Id = "user-1" }, false)));

    [Fact]
    public void AMembershipLookupFailureRotatesNothingAndDoesNotThrow() =>
        Assert.Empty(Rotation(new FakeUserStores { Fail = true }).OnUserDisabled(
            new UserEvent.DisabledChanged(new ApplicationUser { Id = "user-1" }, true)));

    private static CoinsnapBindingRotation Rotation(ICoinsnapUserStores userStores) =>
        new(new EventAggregator(new Logs()), new FakeBinding(), new ServiceCollection().BuildServiceProvider(),
            NullLogger<CoinsnapBindingRotation>.Instance, userStores);

    private sealed class FakeUserStores : Dictionary<string, string[]>, ICoinsnapUserStores
    {
        public bool Fail { get; init; }

        public Task<IReadOnlyCollection<string>> GetStoreIdsAsync(string userId) =>
            Fail
                ? Task.FromException<IReadOnlyCollection<string>>(new InvalidOperationException("database down"))
                : Task.FromResult<IReadOnlyCollection<string>>(TryGetValue(userId, out var stores) ? stores : []);
    }

    private sealed class FakeBinding : ICoinsnapStoreBinding
    {
        public IReadOnlyCollection<string> BoundStores => Bound;
        public string Sign(string storeId) => "b";
        public bool Verify(string storeId, string? binding) => true;
        public Task RotateAsync(string storeId) => Task.CompletedTask;
    }
}
