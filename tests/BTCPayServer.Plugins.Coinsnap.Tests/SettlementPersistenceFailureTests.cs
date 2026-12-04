namespace BTCPayServer.Plugins.Coinsnap.Tests;

/// <summary>
/// Regression for security review finding #4: a failed durable write must not
/// mark an invoice settled in memory or emit the settlement notification.
/// The next verification attempt must be able to persist and notify.
/// </summary>
public class SettlementPersistenceFailureTests
{
    [Fact]
    public async Task FailedSettlementSaveRemainsPendingAndCanBeRetried()
    {
        var clock = new TestClock();
        var store = new FailNextSaveStore();
        var repository = new CoinsnapInvoiceStateRepository(store, clock);
        await repository.AddAsync(TestData.State(clock));

        var notifications = 0;
        repository.Settled += _ => notifications++;

        store.FailNextSave = true;
        await Assert.ThrowsAsync<IOException>(() =>
            repository.MarkSettledAsync(TestData.PaymentHash, TestData.Preimage, clock.UtcNow));

        Assert.True(repository.TryGet(TestData.PaymentHash, "store:store-a", out var pending));
        Assert.False(pending.Settled);
        Assert.Null(pending.Preimage);
        Assert.Equal(0, notifications);

        // Simulate the settlement poller's next successful verification.
        await repository.MarkSettledAsync(TestData.PaymentHash, TestData.Preimage, clock.UtcNow);

        Assert.True(repository.TryGet(TestData.PaymentHash, "store:store-a", out var settled));
        Assert.True(settled.Settled);
        Assert.Equal(TestData.Preimage, settled.Preimage);
        Assert.Equal(1, notifications);

        var reloaded = new CoinsnapInvoiceStateRepository(store, clock);
        await reloaded.EnsureLoadedAsync();
        Assert.True(reloaded.TryGet(TestData.PaymentHash, "store:store-a", out var durable));
        Assert.True(durable.Settled);
        Assert.Equal(TestData.Preimage, durable.Preimage);
    }

    private sealed class FailNextSaveStore : ICoinsnapStateStore
    {
        private CoinsnapPersistedInvoiceStates? _state;
        public bool FailNextSave { get; set; }

        public Task<CoinsnapPersistedInvoiceStates?> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Clone(_state));

        public Task SaveAsync(CoinsnapPersistedInvoiceStates state, CancellationToken cancellationToken = default)
        {
            if (FailNextSave)
            {
                FailNextSave = false;
                throw new IOException("Simulated database write failure");
            }

            _state = Clone(state);
            return Task.CompletedTask;
        }

        private static CoinsnapPersistedInvoiceStates? Clone(CoinsnapPersistedInvoiceStates? state) =>
            state is null ? null : new CoinsnapPersistedInvoiceStates
            {
                Version = state.Version,
                Invoices = state.Invoices.Select(invoice => invoice.Clone()).ToList()
            };
    }
}
