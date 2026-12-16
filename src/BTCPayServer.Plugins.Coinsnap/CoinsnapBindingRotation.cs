using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Lightning;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Coinsnap;

/// <summary>
/// Revokes a store's binding whenever who may manage the store changes, so a manager who is removed
/// or demoted cannot reuse a binding they once saw. The store's own connection is re-saved with the
/// new binding, so the merchant has nothing to do.
/// Only the stores a change actually touches are rotated: an account event never rotates every store,
/// because any user may delete their own account and that must not disturb other merchants.
/// </summary>
public sealed class CoinsnapBindingRotation : EventHostedServiceBase
{
    private readonly ICoinsnapStoreBinding _binding;
    private readonly IServiceProvider _provider;
    private readonly ICoinsnapUserStores _userStores;
    private readonly ILogger<CoinsnapBindingRotation> _logger;
    private IEventAggregatorSubscription? _userDisabled;

    internal CoinsnapBindingRotation(
        EventAggregator eventAggregator,
        ICoinsnapStoreBinding binding,
        IServiceProvider provider,
        ILogger<CoinsnapBindingRotation> logger,
        ICoinsnapUserStores? userStores = null) : base(eventAggregator, logger)
    {
        _binding = binding;
        _provider = provider;
        _userStores = userStores ?? new BtcpayCoinsnapUserStores(provider);
        _logger = logger;
    }

    /// <summary>Queued request to rotate stores resolved when the triggering event was published.</summary>
    internal sealed record RotateStores(IReadOnlyCollection<string> StoreIds);

    protected override void SubscribeToEvents()
    {
        Subscribe<StoreUserEvent.Removed>();
        Subscribe<StoreUserEvent.Updated>();
        Subscribe<StoreRoleEvent.Updated>();
        Subscribe<StoreRoleEvent.Removed>();
        // UserEvent.Deleted is not handled: by then the account's memberships are gone, so it cannot say
        // which stores to rotate. Deleting an account always disables it first, handled below.
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Inline, not queued: Publish runs this while the account still has its memberships, before
        // UserService.DeleteUserAndAssociatedData deletes it (it disables the account first).
        _userDisabled = EventAggregator.Subscribe<UserEvent.DisabledChanged>(e => OnUserDisabled(e));
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _userDisabled?.Dispose();
        _userDisabled = null;
        await base.StopAsync(cancellationToken);
    }

    /// <summary>
    /// Resolves the bound stores of a user who was just disabled (or is being deleted) and queues their
    /// rotation. Returns the stores queued.
    /// </summary>
    internal IReadOnlyCollection<string> OnUserDisabled(UserEvent.DisabledChanged evt)
    {
        if (!evt.Disabled || string.IsNullOrEmpty(evt.User?.Id))
            return [];
        try
        {
            var userStores = _userStores.GetStoreIdsAsync(evt.User.Id).GetAwaiter().GetResult();
            var bound = _binding.BoundStores.ToHashSet(StringComparer.Ordinal);
            var affected = userStores.Where(bound.Contains).Distinct(StringComparer.Ordinal).ToArray();
            if (affected.Length > 0)
                PushEvent(new RotateStores(affected));
            return affected;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not resolve the stores of a disabled user to rotate their Coinsnap bindings");
            return [];
        }
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        foreach (var storeId in AffectedStoreIds(evt, _binding.BoundStores))
            await RotateWithRetryAsync(storeId, cancellationToken);
    }

    /// <summary>
    /// The stores an event touches. A store user or store role names its store. A server-wide role (no
    /// store) can change permissions in any store, but only a server admin can change one, so it still
    /// rotates every bound store. Account events are resolved inline into <see cref="RotateStores"/>.
    /// </summary>
    internal static IReadOnlyCollection<string> AffectedStoreIds(object evt, IReadOnlyCollection<string> boundStores) =>
        evt switch
        {
            RotateStores e => e.StoreIds,
            StoreUserEvent e when !string.IsNullOrWhiteSpace(e.StoreId) => [e.StoreId],
            StoreRoleEvent e when !string.IsNullOrWhiteSpace(e.StoreId) => [e.StoreId],
            StoreRoleEvent => boundStores.ToArray(),
            _ => []
        };

    private async Task RotateWithRetryAsync(string storeId, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await RotateAsync(storeId);
                return;
            }
            catch (Exception ex) when (attempt < 3 && !cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Rotating the Coinsnap binding of store {StoreId} failed, retrying", CoinsnapLogMask.StoreId(storeId));
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Could not rotate the Coinsnap binding of store {StoreId}", CoinsnapLogMask.StoreId(storeId));
                return;
            }
        }
    }

    /// <summary>Issues the store a new binding and re-saves its Coinsnap connection with it.</summary>
    public async Task<string?> RotateAsync(string storeId)
    {
        await _binding.RotateAsync(storeId);

        // Resolved lazily, as in BtcpayCoinsnapStoreConfigLookup: the handlers depend on this plugin.
        var stores = _provider.GetRequiredService<StoreRepository>();
        var handlers = _provider.GetRequiredService<PaymentMethodHandlerDictionary>();
        var store = await stores.FindStore(storeId);
        if (store is null)
            return null;
        var paymentMethodId = PaymentTypes.LN.GetPaymentMethodId("BTC");
        var config = store.GetPaymentMethodConfig<LightningPaymentMethodConfig>(paymentMethodId, handlers);
        if (config?.ConnectionString is not { } current)
            return null;

        Dictionary<string, string> values;
        try
        {
            values = LightningConnectionStringHelper.ExtractValues(current, out var type);
            if (!type.Equals(CoinsnapConstants.ConnectionType, StringComparison.OrdinalIgnoreCase))
                return null;
        }
        catch (FormatException)
        {
            return null;
        }
        // Only a connection this store was issued is renewed; anything else stays revoked.
        if (!values.TryGetValue("store-id", out var claimed) || claimed != storeId ||
            !values.TryGetValue("ln-address", out var address))
            return null;

        config.ConnectionString = CoinsnapLightningConnectionStringHandler.Build(address, storeId, _binding.Sign(storeId));
        store.SetPaymentMethodConfig(handlers[paymentMethodId], config);
        await stores.UpdateStore(store);
        _logger.LogInformation("Rotated the Coinsnap binding of store {StoreId}", CoinsnapLogMask.StoreId(storeId));
        return config.ConnectionString;
    }
}

/// <summary>The stores a user is a member of.</summary>
internal interface ICoinsnapUserStores
{
    Task<IReadOnlyCollection<string>> GetStoreIdsAsync(string userId);
}

internal sealed class BtcpayCoinsnapUserStores(IServiceProvider provider) : ICoinsnapUserStores
{
    public async Task<IReadOnlyCollection<string>> GetStoreIdsAsync(string userId)
    {
        // Resolved lazily, as in CoinsnapBindingRotation.RotateAsync.
        var stores = provider.GetRequiredService<StoreRepository>();
        return (await stores.GetStoresByUserId(userId)).Select(s => s.Id).ToArray();
    }
}
