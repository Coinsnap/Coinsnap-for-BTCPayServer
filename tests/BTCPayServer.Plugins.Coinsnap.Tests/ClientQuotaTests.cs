using System.Net;
using System.Security.Claims;
using BTCPayServer.Lightning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Network = NBitcoin.Network;

namespace BTCPayServer.Plugins.Coinsnap.Tests;

/// <summary>Security review #1: one anonymous client must not be able to fill a store's payable slots.</summary>
public class ClientQuotaTests
{
    private sealed class FixedClient(string? client) : ICoinsnapClientSource
    {
        public string? Client { get; set; } = client;
        public Task<string?> CurrentClientAsync(string? storeId, CancellationToken cancellationToken) =>
            Task.FromResult(Client);
    }

    [Theory]
    [InlineData("203.0.113.7", "v4:203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "v4:203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "v6:20010db800010002::/64")]
    public void ClientKeyGroupsIpv6ByPrefix(string address, string expected) =>
        Assert.Equal(expected, CoinsnapClientQuota.ClientKey(IPAddress.Parse(address)));

    [Fact]
    public void AddressesInsideOneIpv6SubnetShareAKey()
    {
        Assert.Equal(
            CoinsnapClientQuota.ClientKey(IPAddress.Parse("2001:db8:1:2::1")),
            CoinsnapClientQuota.ClientKey(IPAddress.Parse("2001:db8:1:2:ffff::9")));
        Assert.NotEqual(
            CoinsnapClientQuota.ClientKey(IPAddress.Parse("2001:db8:1:2::1")),
            CoinsnapClientQuota.ClientKey(IPAddress.Parse("2001:db8:1:3::1")));
    }

    [Fact]
    public async Task RefusesTheClientOnlyOnceItHoldsItsQuota()
    {
        var clock = new TestClock();
        var quota = new CoinsnapClientQuota(new FixedClient("v4:198.51.100.1"), clock);
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient; i++)
        {
            using var held = await quota.ReserveAsync("store:a", "a", CancellationToken.None);
            held!.Commit(clock.UtcNow.AddMinutes(15));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            quota.ReserveAsync("store:a", "a", CancellationToken.None));
        Assert.Equal(CoinsnapClientQuota.MaxPayablePerClient, quota.Held("store:a", "v4:198.51.100.1"));
    }

    [Fact]
    public async Task ExpiredInvoicesFreeTheirSlots()
    {
        var clock = new TestClock();
        var quota = new CoinsnapClientQuota(new FixedClient("v4:198.51.100.1"), clock);
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient; i++)
            (await quota.ReserveAsync("store:a", "a", CancellationToken.None))!.Commit(clock.UtcNow.AddMinutes(15));

        clock.UtcNow = clock.UtcNow.AddMinutes(15).AddSeconds(1);

        using var next = await quota.ReserveAsync("store:a", "a", CancellationToken.None);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task OtherClientsAndOtherStoresKeepTheirOwnQuota()
    {
        var clock = new TestClock();
        var source = new FixedClient("v4:198.51.100.1");
        var quota = new CoinsnapClientQuota(source, clock);
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient; i++)
            (await quota.ReserveAsync("store:a", "a", CancellationToken.None))!.Commit(clock.UtcNow.AddMinutes(15));

        using (var otherStore = await quota.ReserveAsync("store:b", "b", CancellationToken.None))
            Assert.NotNull(otherStore);

        source.Client = "v4:198.51.100.2";
        using var otherClient = await quota.ReserveAsync("store:a", "a", CancellationToken.None);
        Assert.NotNull(otherClient);
    }

    [Fact]
    public async Task AFailedMintGivesItsSlotBack()
    {
        var clock = new TestClock();
        var quota = new CoinsnapClientQuota(new FixedClient("v4:198.51.100.1"), clock);
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient + 5; i++)
        {
            // Never committed, as when Coinsnap refuses the callback.
            using var held = await quota.ReserveAsync("store:a", "a", CancellationToken.None);
        }

        Assert.Equal(0, quota.Held("store:a", "v4:198.51.100.1"));
    }

    [Fact]
    public async Task ExemptRequestsAreNeverCounted()
    {
        var quota = new CoinsnapClientQuota(new FixedClient(null), new TestClock());
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient * 3; i++)
            Assert.Null(await quota.ReserveAsync("store:a", "a", CancellationToken.None));
    }

    [Fact]
    public async Task ServiceRefusesBeforeAskingCoinsnapAndKeepsIssuedInvoices()
    {
        var clock = new TestClock();
        var handler = new ScriptedHttpHandler();
        var parser = new FakeBolt11Parser();
        var repository = new CoinsnapInvoiceStateRepository(new MemoryStateStore(), clock);
        await repository.EnsureLoadedAsync();
        var quota = new CoinsnapClientQuota(new FixedClient("v4:198.51.100.1"), clock);
        var service = new CoinsnapLnurlService(
            new CoinsnapHttpClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) }),
            parser, repository, clock, NullLogger<CoinsnapLnurlService>.Instance, quota: quota);

        // Metadata is cached after the first invoice, so only the first mint fetches it.
        handler.EnqueueJson(TestData.Metadata());
        for (var i = 0; i < CoinsnapClientQuota.MaxPayablePerClient; i++)
        {
            var hash = i.ToString("x64");
            parser.Add($"bolt-{i}", hash, 25_000, clock.UtcNow.AddMinutes(15));
            handler.EnqueueJson($$"""{"pr":"bolt-{{i}}","verify":"https://coinsnap.app/verify/{{hash}}"}""");
            await Create(service);
        }
        var requestsBefore = handler.Requests.Count;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(service));

        Assert.Equal(requestsBefore, handler.Requests.Count);
        Assert.Equal(CoinsnapClientQuota.MaxPayablePerClient, repository.Snapshot("store:store-a").Count);
    }

    [Fact]
    public async Task ARefusedCallbackDoesNotUseUpTheQuota()
    {
        var clock = new TestClock();
        var handler = new ScriptedHttpHandler();
        var repository = new CoinsnapInvoiceStateRepository(new MemoryStateStore(), clock);
        await repository.EnsureLoadedAsync();
        var quota = new CoinsnapClientQuota(new FixedClient("v4:198.51.100.1"), clock);
        var service = new CoinsnapLnurlService(
            new CoinsnapHttpClient(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) }),
            new FakeBolt11Parser(), repository, clock, NullLogger<CoinsnapLnurlService>.Instance, quota: quota);

        handler.EnqueueJson(TestData.Metadata());
        handler.EnqueueJson("""{"status":"ERROR","reason":"busy"}""");
        await Assert.ThrowsAnyAsync<Exception>(() => Create(service));

        Assert.Equal(0, quota.Held("store:store-a", "v4:198.51.100.1"));
    }

    [Fact]
    public async Task HttpSourceExemptsCallsOutsideAWebRequest()
    {
        var source = new HttpContextCoinsnapClientSource(new HttpContextAccessor());
        Assert.Null(await source.CurrentClientAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task HttpSourceKeysAnonymousVisitorsByAddress()
    {
        var context = Context("2001:db8:1:2::5", authenticated: false, allowed: false);
        var source = new HttpContextCoinsnapClientSource(new HttpContextAccessor { HttpContext = context });
        Assert.Equal("v6:20010db800010002::/64", await source.CurrentClientAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task HttpSourceExemptsStaffWhoCanViewTheStoresInvoices()
    {
        var staff = Context("198.51.100.1", authenticated: true, allowed: true);
        var source = new HttpContextCoinsnapClientSource(new HttpContextAccessor { HttpContext = staff });
        Assert.Null(await source.CurrentClientAsync("a", CancellationToken.None));
    }

    [Fact]
    public async Task HttpSourceCountsSignedInUsersWithoutAccessToTheStore()
    {
        var stranger = Context("198.51.100.1", authenticated: true, allowed: false);
        var source = new HttpContextCoinsnapClientSource(new HttpContextAccessor { HttpContext = stranger });
        Assert.Equal("v4:198.51.100.1", await source.CurrentClientAsync("a", CancellationToken.None));
    }

    private static Task<LightningInvoice> Create(CoinsnapLnurlService service) =>
        service.CreateInvoiceAsync(
            CoinsnapLightningAddress.Parse("yourname@coinsnap.app"), "store:store-a", "store-a", Network.Main,
            LightMoney.MilliSatoshis(25_000), TimeSpan.FromMinutes(15), null, CancellationToken.None);

    private static DefaultHttpContext Context(string ip, bool authenticated, bool allowed)
    {
        var services = new ServiceCollection()
            .AddSingleton<IAuthorizationService>(new FixedAuthorization(allowed))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        if (authenticated)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "u")], "test"));
        return context;
    }

    private sealed class FixedAuthorization(bool allowed) : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource,
            IEnumerable<IAuthorizationRequirement> requirements) =>
            Task.FromResult(allowed ? AuthorizationResult.Success() : AuthorizationResult.Failed());

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) =>
            Task.FromResult(allowed && resource is "a" && policyName == BTCPayServer.Client.Policies.CanViewInvoices
                ? AuthorizationResult.Success()
                : AuthorizationResult.Failed());
    }
}
