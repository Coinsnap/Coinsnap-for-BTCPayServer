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
/// </summary>
public sealed class CoinsnapBindingRotation : EventHostedServiceBase
{
    private readonly ICoinsnapStoreBinding _binding;
    private readonly IServiceProvider _provider;
    private readonly ILogger<CoinsnapBindingRotation> _logger;

    internal CoinsnapBindingRotation(
        EventAggregator eventAggregator,
        ICoinsnapStoreBinding binding,
        IServiceProvider provider,
        ILogger<CoinsnapBindingRotation> logger) : base(eventAggregator, logger)
    {
        _binding = binding;
        _provider = provider;
        _logger = logger;
    }

    protected override void SubscribeToEvents()
    {
        Subscribe<StoreUserEvent.Removed>();
        Subscribe<StoreUserEvent.Updated>();
        Subscribe<StoreRoleEvent.Updated>();
        Subscribe<StoreRoleEvent.Removed>();
        // UserEvent.Deleted / DisabledChanged do not identify a store. Rotating every
        // bound store on these events lets an unrelated account affect all merchants.
        // StoreUserEvent.Removed / Updated provide the actual affected store ID.
        // Account-level revocation must be addressed separately with scoped membership data.
    }

    protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
    {
        var stores = AffectedStoreIds(evt);
        // Never rotate every store in response to an unscoped user/role event.
        foreach (var storeId in stores)
            await RotateWithRetryAsync(storeId, cancellationToken);
    }

    // BTCPay 2.4.7 supplies the affected store for these events. A missing store ID
    // must not be interpreted as a server-wide authorization to rotate every binding.
    internal static IReadOnlyCollection<string> AffectedStoreIds(object evt)
    {
        var storeId = evt switch
        {
            StoreUserEvent e => e.StoreId,
            StoreRoleEvent e => e.StoreId,
            _ => null
        };
        return string.IsNullOrWhiteSpace(storeId) ? [] : [storeId];
    }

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
