using System.Net;
using BTCPayServer.Client;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace BTCPayServer.Plugins.Coinsnap;

/// <summary>Who is asking for a Lightning invoice. Null means the request is not subject to the quota.</summary>
internal interface ICoinsnapClientSource
{
    Task<string?> CurrentClientAsync(string? storeId, CancellationToken cancellationToken);
}

/// <summary>
/// Caps how many still-payable Coinsnap invoices one anonymous client can hold per store, so a single client
/// cannot fill the store's <see cref="CoinsnapRetention.MaxPayablePerStore"/> slots and lock out other customers
/// (security review #1). Only new requests over the quota are refused; nothing already issued is dropped,
/// because a BOLT11 that was handed out can still be paid.
/// </summary>
internal sealed class CoinsnapClientQuota
{
    // A real customer holds one BOLT11 per checkout, and a few more after partial payments or several tabs.
    public const int MaxPayablePerClient = 10;

    // Upper bound for a callback that has not returned yet; afterwards the slot lives until the BOLT11 expires.
    private static readonly TimeSpan PendingHold = TimeSpan.FromMinutes(2);

    private readonly ICoinsnapClientSource _clients;
    private readonly ICoinsnapClock _clock;
    private readonly Dictionary<string, List<Slot>> _slots = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public CoinsnapClientQuota(ICoinsnapClientSource clients, ICoinsnapClock clock)
    {
        _clients = clients;
        _clock = clock;
    }

    /// <summary>
    /// Holds a slot for an invoice about to be minted, or throws if this client already holds its quota for
    /// this connection. Returns null when the request is exempt (store staff, or no web request at all).
    /// </summary>
    public async Task<Reservation?> ReserveAsync(
        string connectionIdentity,
        string? storeId,
        CancellationToken cancellationToken)
    {
        var client = await _clients.CurrentClientAsync(storeId, cancellationToken);
        if (client is null)
            return null;

        var key = $"{connectionIdentity}|{client}";
        var now = _clock.UtcNow;
        var slot = new Slot { Until = now + PendingHold };
        lock (_lock)
        {
            if (!_slots.TryGetValue(key, out var held))
                _slots[key] = held = [];
            held.RemoveAll(s => s.Until <= now);
            if (held.Count >= MaxPayablePerClient)
                throw new InvalidOperationException(
                    "Too many unpaid Lightning invoices were requested from this connection; pay or let one expire first.");
            held.Add(slot);
            PruneEmpty(now);
        }
        return new Reservation(this, key, slot);
    }

    internal int Held(string connectionIdentity, string client)
    {
        var now = _clock.UtcNow;
        lock (_lock)
            return _slots.TryGetValue($"{connectionIdentity}|{client}", out var held)
                ? held.Count(s => s.Until > now)
                : 0;
    }

    private void Commit(Slot slot, DateTimeOffset expiresAt)
    {
        lock (_lock)
            slot.Until = expiresAt;
    }

    private void Release(string key, Slot slot)
    {
        lock (_lock)
        {
            if (_slots.TryGetValue(key, out var held) && held.Remove(slot) && held.Count == 0)
                _slots.Remove(key);
        }
    }

    // Keys of clients whose invoices have all expired would otherwise accumulate for as long as the server runs.
    private void PruneEmpty(DateTimeOffset now)
    {
        if (_slots.Count < 1024)
            return;
        foreach (var key in _slots.Where(p => p.Value.All(s => s.Until <= now)).Select(p => p.Key).ToList())
            _slots.Remove(key);
    }

    internal sealed class Slot
    {
        public DateTimeOffset Until { get; set; }
    }

    /// <summary>A held slot: committed once the invoice exists, released if minting fails.</summary>
    internal sealed class Reservation : IDisposable
    {
        private readonly CoinsnapClientQuota _quota;
        private readonly string _key;
        private readonly Slot _slot;
        private bool _done;

        internal Reservation(CoinsnapClientQuota quota, string key, Slot slot)
        {
            _quota = quota;
            _key = key;
            _slot = slot;
        }

        public void Commit(DateTimeOffset expiresAt)
        {
            _quota.Commit(_slot, expiresAt);
            _done = true;
        }

        public void Dispose()
        {
            if (!_done)
                _quota.Release(_key, _slot);
            _done = true;
        }
    }

    /// <summary>
    /// IPv4 addresses count individually; IPv6 addresses by /64, the block one subscriber usually gets, so
    /// rotating addresses inside it does not mint a fresh quota.
    /// </summary>
    internal static string ClientKey(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            return "v6:" + Convert.ToHexString(address.GetAddressBytes(), 0, 8).ToLowerInvariant() + "::/64";
        return "v4:" + address;
    }
}

/// <summary>
/// The current web request's client. BTCPay resolves X-Forwarded-For before this runs, so behind its reverse
/// proxy this is the real client. Staff who can view the store's invoices, Greenfield calls with such a key,
/// and invoices created outside a web request (background jobs) are exempt.
/// </summary>
internal sealed class HttpContextCoinsnapClientSource : ICoinsnapClientSource
{
    private readonly IHttpContextAccessor _accessor;

    public HttpContextCoinsnapClientSource(IHttpContextAccessor? accessor = null) =>
        _accessor = accessor ?? new HttpContextAccessor();

    public async Task<string?> CurrentClientAsync(string? storeId, CancellationToken cancellationToken)
    {
        var context = _accessor.HttpContext;
        if (context?.Connection.RemoteIpAddress is not { } address)
            return null;

        if (storeId is not null && context.User.Identity?.IsAuthenticated is true &&
            context.RequestServices.GetService<IAuthorizationService>() is { } authorization &&
            (await authorization.AuthorizeAsync(context.User, storeId, Policies.CanViewInvoices)).Succeeded)
        {
            return null;
        }

        return CoinsnapClientQuota.ClientKey(address);
    }
}
