using NBitcoin;

namespace BTCPayServer.Plugins.Coinsnap.ReleaseGate;

/// <summary>
/// Security review #3. After a partial payment BTCPay replaces the invoice's BOLT11 and cancels the old
/// one, but Coinsnap cannot revoke a BOLT11 it already issued: a customer can still pay the old one. That
/// payment must reach BTCPay rather than leave sats at Coinsnap with no record.
/// </summary>
[Collection(GateCollection.Name)]
[Trait("Category", "ReleaseGate")]
public sealed class ReplacedBolt11Tests
{
    private readonly GateFixture _gate;

    public ReplacedBolt11Tests(GateFixture gate) => _gate = gate;

    [Fact]
    public async Task Paying_the_bolt11_replaced_after_a_partial_payment_is_still_recorded()
    {
        var store = await _gate.Greenfield.CreateStoreAsync("gate-replaced-bolt11");
        await _gate.Greenfield.SetCoinsnapLightningAsync(store, GateConfig.LightningAddress);
        await _gate.Greenfield.SetOnChainAsync(store, new ExtKey().Neuter().GetWif(Network.RegTest).ToString());

        var invoice = await _gate.Greenfield.CreateInvoiceAsync(store, "0.00020000", "BTC", "BTC-CHAIN", "BTC-LN");
        var original = await _gate.Greenfield.GetLightningDestinationAsync(store, invoice);
        var address = await _gate.Greenfield.GetOnChainDestinationAsync(store, invoice);

        await _gate.Payer.SendOnChainAsync(address, 5_000);
        var replacement = await WaitForReplacementAsync(store, invoice, original, TimeSpan.FromMinutes(3));
        Assert.NotEqual(original, replacement);

        // The customer pays the BOLT11 they scanned first, which BTCPay has already cancelled.
        await _gate.Payer.PayAsync(original);

        Assert.Equal(1, await _gate.Greenfield.WaitForPaymentCountAsync(
            store, invoice, 1, TimeSpan.FromMinutes(3)));
        Assert.NotEqual("New", await _gate.Greenfield.GetStatusAsync(store, invoice));
    }

    private async Task<string> WaitForReplacementAsync(
        string store, string invoice, string original, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var current = await _gate.Greenfield.TryGetLightningDestinationAsync(store, invoice);
            if (current is not null && current != original)
                return current;
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        throw new TimeoutException($"BTCPay never replaced the BOLT11 of invoice {invoice} after the partial payment.");
    }
}
