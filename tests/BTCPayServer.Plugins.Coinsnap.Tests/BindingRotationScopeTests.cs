using BTCPayServer.Data;
using BTCPayServer.Events;

namespace BTCPayServer.Plugins.Coinsnap.Tests;

/// <summary>Review finding #2: unscoped account events must not rotate all merchants' bindings.</summary>
public class BindingRotationScopeTests
{
    [Fact]
    public void RemovingStoreUserRotatesOnlyThatStore()
    {
        Assert.Equal(new[] { "store-A" },
            CoinsnapBindingRotation.AffectedStoreIds(new StoreUserEvent.Removed("store-A", "user-1")));
    }

    [Fact]
    public void UpdatingStoreUserRotatesOnlyThatStore()
    {
        Assert.Equal(new[] { "store-B" },
            CoinsnapBindingRotation.AffectedStoreIds(new StoreUserEvent.Updated("store-B", "user-1", "role")));
    }

    [Fact]
    public void UpdatingStoreRoleRotatesOnlyThatStore()
    {
        Assert.Equal(new[] { "store-C" },
            CoinsnapBindingRotation.AffectedStoreIds(new StoreRoleEvent.Updated("store-C", "role")));
    }

    [Fact]
    public void GlobalRoleChangeCannotRotateAllStores()
    {
        Assert.Empty(CoinsnapBindingRotation.AffectedStoreIds(new StoreRoleEvent.Updated("", "role")));
    }

    [Fact]
    public void UnscopedUserEventCannotRotateAnyStore()
    {
        Assert.Empty(CoinsnapBindingRotation.AffectedStoreIds(new UserEvent.Deleted(new ApplicationUser())));
    }
}
