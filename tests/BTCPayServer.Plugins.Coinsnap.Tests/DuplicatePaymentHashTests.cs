namespace BTCPayServer.Plugins.Coinsnap.Tests;
public class DuplicatePaymentHashTests
{
    [Fact]
    public async Task SameHashWithinOneStoreCannotReplaceFirstInvoice()
    {
        var clock = new TestClock();
        var repo = new CoinsnapInvoiceStateRepository(new MemoryStateStore(), clock);
        var original = TestData.State(clock, raw: "bolt-original", identity: "store:a");
        await repo.AddAsync(original);
        var replacement = TestData.State(clock, raw: "bolt-amount-changed", identity: "store:a");
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.AddAsync(replacement));
        Assert.True(repo.TryGet(original.PaymentHash, "store:a", out var kept));
        Assert.Equal("bolt-original", kept.Bolt11);
    }

    [Fact]
    public async Task SameHashAcrossDifferentStoresIsRejected()
    {
        var clock = new TestClock();
        var repo = new CoinsnapInvoiceStateRepository(new MemoryStateStore(), clock);
        var original = TestData.State(clock, identity: "store:a");
        await repo.AddAsync(original);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.AddAsync(TestData.State(clock, identity: "store:b")));
        Assert.False(repo.TryGet(original.PaymentHash, "store:b", out _));
    }
}
