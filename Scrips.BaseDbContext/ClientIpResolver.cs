using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace Scrips.BaseDbContext;

/// <summary>
/// PROD-4181: the caller's IP for the audit trail, resolved server-side.
/// <para>
/// Browsers stop sending the <c>IpAddress</c> header (they looked their IP up from an Azure Function whose key shipped
/// in the bundle). Reading only that header would leave every audit row without an IP. This is the same order as
/// <c>Scrips.Common.Core</c> <c>ClientIpExtensions.GetClientIpAddress</c> (PROD-2453). Scrips.Core does not reference
/// Common.Core, so the logic is kept here too: keep the two in step. Both run the same test vectors
/// (<c>client-ip-vectors.json</c>, pinned by SHA-256 in both repos).
/// </para>
/// <para>
/// PROD-4376: every header value must be an IP address, and once a trust list is set
/// (<see cref="TrustList.Current"/>, env <c>ClientIp__TrustedNetworks</c>) the headers are read only from a trusted
/// TCP peer.
/// </para>
/// </summary>
public static class ClientIpResolver
{
    /// <summary>Header the apps and the gRPC server hop send. Header names are case-insensitive.</summary>
    public const string ClientIpHeaderName = "IpAddress";

    /// <summary>Proxy header set by the ingress.</summary>
    public const string ForwardedForHeaderName = "X-Forwarded-For";

    /// <summary>Returned when nothing resolves. Never null or empty.</summary>
    public const string UnknownIpAddress = "0.0.0.0";

    /// <summary>Longest text accepted as an address (an IPv6 address with an IPv4 tail is 45).</summary>
    private const int MaxAddressLength = 45;

    /// <summary>Resolves with <see cref="TrustList.Current"/>. See <see cref="Resolve(HttpContext, TrustList)"/>.</summary>
    public static string Resolve(HttpContext? httpContext) => Resolve(httpContext, TrustList.Current);

    /// <summary>
    /// Every header value must be an IP address; one that is not falls through to the next source.
    /// <para><b>No trust list</b>: the <c>IpAddress</c> header, the first (left-most) <c>X-Forwarded-For</c> entry,
    /// <c>Connection.RemoteIpAddress</c>, then <see cref="UnknownIpAddress"/>.</para>
    /// <para><b>Trust list set</b>: when the TCP peer is trusted, the <c>IpAddress</c> header, then the right-most
    /// <c>X-Forwarded-For</c> entry that is not itself trusted. Otherwise, or when neither resolves, the peer; then
    /// <see cref="UnknownIpAddress"/>.</para>
    /// </summary>
    /// <param name="httpContext">The current request, or null.</param>
    /// <param name="trust">Which peers may set the address. Null means <see cref="TrustList.Legacy"/>.</param>
    /// <returns>A non-null, non-empty IP string.</returns>
    public static string Resolve(HttpContext? httpContext, TrustList? trust)
    {
        if (httpContext == null)
            return UnknownIpAddress;

        trust ??= TrustList.Legacy;
        var headers = httpContext.Request?.Headers;
        var peer = httpContext.Connection?.RemoteIpAddress;

        if (!trust.IsConfigured || trust.Trusts(peer))
        {
            var headerIp = FirstAddress(headers?[ClientIpHeaderName].ToString());
            if (headerIp != null)
                return headerIp;

            var forwardedIp = trust.IsConfigured
                ? RightMostUntrustedAddress(headers?[ForwardedForHeaderName].ToString(), trust)
                : FirstAddress(headers?[ForwardedForHeaderName].ToString());
            if (forwardedIp != null)
                return forwardedIp;
        }

        var remoteIp = peer?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
            return remoteIp.Trim();

        return UnknownIpAddress;
    }

    private static string? FirstAddress(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        foreach (var entry in headerValue.Split(','))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length > 0)
                return IsAddress(trimmed, out _) ? trimmed : null;
        }

        return null;
    }

    private static string? RightMostUntrustedAddress(string? headerValue, TrustList trust)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        string? lastTrusted = null;
        var entries = headerValue.Split(',');
        for (int i = entries.Length - 1; i >= 0; i--)
        {
            var trimmed = entries[i].Trim();
            if (trimmed.Length == 0)
                continue;
            if (!IsAddress(trimmed, out var address))
                break;
            if (!trust.Trusts(address))
                return trimmed;
            lastTrusted = trimmed;
        }

        return lastTrusted;
    }

    /// <summary>A full IPv4 (four parts) or IPv6 address; TryParse alone also accepts "1" or "10.32".</summary>
    private static bool IsAddress(string value, out IPAddress? address)
    {
        address = null;
        if (value.Length > MaxAddressLength || !IPAddress.TryParse(value, out var parsed))
            return false;
        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && value.Split('.').Length != 4)
            return false;
        address = parsed;
        return true;
    }

    /// <summary>
    /// PROD-4376: which TCP peers may set the client IP. Same rules as <c>Scrips.Common.Core</c> <c>ClientIpTrust</c>.
    /// Not configured (<see cref="Legacy"/>): the order above. Configured: headers only from a peer inside a listed
    /// network; a set value with no valid network trusts no peer.
    /// </summary>
    public sealed class TrustList
    {
        /// <summary>The configuration key (environment variable <c>ClientIp__TrustedNetworks</c>).</summary>
        public const string TrustedNetworksKey = "ClientIp:TrustedNetworks";

        /// <summary>The environment variable read when nothing was configured in code.</summary>
        public const string TrustedNetworksEnvironmentVariable = "ClientIp__TrustedNetworks";

        private static readonly object Gate = new();
        private static TrustList? current;

        private TrustList(IReadOnlyList<IPNetwork>? networks)
        {
            Networks = networks;
        }

        /// <summary>No list: the legacy order (with IP validation).</summary>
        public static TrustList Legacy { get; } = new(null);

        /// <summary>Set by <see cref="Configure"/>, otherwise read once from the environment variable, otherwise <see cref="Legacy"/>.</summary>
        public static TrustList Current
        {
            get
            {
                var value = current;
                if (value != null)
                    return value;
                lock (Gate)
                {
                    current ??= FromSetting(Environment.GetEnvironmentVariable(TrustedNetworksEnvironmentVariable));
                    return current;
                }
            }
        }

        /// <summary>The trusted networks, or null for <see cref="Legacy"/>.</summary>
        public IReadOnlyList<IPNetwork>? Networks { get; }

        /// <summary>True when a list is set (even an empty one).</summary>
        public bool IsConfigured => Networks != null;

        /// <summary>Builds a list; entries that are not a CIDR network (prefix required) are dropped. Null: <see cref="Legacy"/>.</summary>
        public static TrustList FromNetworks(IEnumerable<string?>? cidrs)
        {
            if (cidrs == null)
                return Legacy;

            var networks = new List<IPNetwork>();
            foreach (var cidr in cidrs)
            {
                if (!string.IsNullOrWhiteSpace(cidr) && cidr.Contains('/') && IPNetwork.TryParse(cidr.Trim(), out var network))
                    networks.Add(network);
            }

            return new TrustList(networks);
        }

        /// <summary>Reads <see cref="TrustedNetworksKey"/> (a comma-separated string or an array); missing or blank: <see cref="Legacy"/>.</summary>
        public static TrustList FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var section = configuration.GetSection(TrustedNetworksKey);
            var items = section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
            return items.Count > 0 ? FromNetworks(items) : FromSetting(section.Value);
        }

        /// <summary>Makes <see cref="FromConfiguration"/> the process-wide setting.</summary>
        public static void Configure(IConfiguration configuration)
        {
            var trust = FromConfiguration(configuration);
            lock (Gate)
                current = trust;
        }

        /// <summary>True when <paramref name="address"/> is inside a trusted network (IPv4-mapped IPv6 compared as IPv4).</summary>
        public bool Trusts(IPAddress? address)
        {
            if (address == null || Networks == null)
                return false;
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            return Networks.Any(n => n.Contains(address));
        }

        private static TrustList FromSetting(string? value) =>
            string.IsNullOrWhiteSpace(value) ? Legacy : FromNetworks(value.Split(','));
    }
}
