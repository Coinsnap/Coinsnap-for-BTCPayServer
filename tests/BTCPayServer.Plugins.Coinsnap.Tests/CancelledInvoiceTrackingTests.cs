using Microsoft.Extensions.Logging.Abstractions;
using Network = NBitcoin.Network;

namespace BTCPayServer.Plugins.Coinsnap.Tests;
public class CancelledInvoiceTrackingTests
{
    [Fact]
    public async Task CancelInvoiceKeepsLightningInvoiceTracked()
    {
        var clock = new TestClock();
        var states = new CoinsnapInvoiceStateRepository(new MemoryStateStore(), clock);
        await states.AddAsync(TestData.State(clock));
        var service = new CoinsnapLnurlService(
            new CoinsnapHttpClient(new HttpClient(new ScriptedHttpHandler())),
            new FakeBolt11Parser(), states, clock, NullLogger<CoinsnapLnurlService>.Instance);
        var client = new CoinsnapLnAddressLightningClient(
            CoinsnapLightningAddress.Parse("yourname@coinsnap.app"), "store:store-a",
            "store-a", Network.Main, service, states,
            FakeStoreConfigLookup.Declaring("store-a", "yourname@coinsnap.app"));
        await client.CancelInvoice(TestData.PaymentHash);
        Assert.True(states.TryGet(TestData.PaymentHash, "store:store-a", out var state));
        Assert.False(state.Settled);
    }
}
