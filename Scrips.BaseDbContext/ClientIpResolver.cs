using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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
    /// <para><b>Trust list set</b>: when the TCP peer is trusted and <c>X-Forwarded-For</c> is present (the request
    /// came through a proxy), its right-most entry that is not itself trusted; <c>IpAddress</c> is then ignored,
    /// because a proxy may pass it through from the caller. With no <c>X-Forwarded-For</c> (a direct in-cluster hop),
    /// the <c>IpAddress</c> header. Otherwise, or when nothing resolves, the peer; then
    /// <see cref="UnknownIpAddress"/>.</para>
    /// <para><b>Trust list set, request made by our own code</b> (an event handler; it has no peer): the
    /// <c>IpAddress</c> header that our code set. <c>X-Forwarded-For</c> is not read.</para>
    /// <para>The result is the parsed address (<see cref="IPAddress.ToString"/>), without a port.</para>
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

        if (!trust.IsConfigured)
        {
            var headerIp = FirstAddress(headers?[ClientIpHeaderName].ToString())
                ?? FirstAddress(headers?[ForwardedForHeaderName].ToString());
            if (headerIp != null)
                return headerIp;
        }
        else if (trust.Trusts(peer))
        {
            // The ingress appends the address it saw to X-Forwarded-For but may pass a caller's IpAddress header
            // through, so when the request came through a proxy only X-Forwarded-For counts. IpAddress is read
            // only on a direct in-cluster hop (no X-Forwarded-For), where the calling service set it.
            var forwardedFor = headers?[ForwardedForHeaderName].ToString();
            var headerIp = string.IsNullOrWhiteSpace(forwardedFor)
                ? FirstAddress(headers?[ClientIpHeaderName].ToString())
                : RightMostUntrustedAddress(forwardedFor, trust);
            if (headerIp != null)
                return headerIp;
        }
        else if (IsMadeByOurCode(httpContext))
        {
            // An event handler builds its own request and puts the event's address in IpAddress. Requests from a
            // caller must not come here: see the three signs of IsMadeByOurCode.
            var headerIp = FirstAddress(headers?[ClientIpHeaderName].ToString());
            if (headerIp != null)
                return headerIp;
        }

        var remoteIp = peer?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
            return remoteIp.Trim();

        return UnknownIpAddress;
    }

    /// <summary>
    /// Tells a request that our own code made with <c>new DefaultHttpContext()</c> from a caller's request. Each sign
    /// is weak alone, so all three must hold:
    /// <list type="bullet">
    /// <item><description>no peer address. A server can also have none (a Unix socket, or a
    /// middleware that clears it);</description></item>
    /// <item><description>the plain <see cref="HttpRequestFeature"/>. Kestrel brings its own, but SignalR
    /// long polling copies the caller's request, with its headers, into a new context that also has the plain one;
    /// </description></item>
    /// <item><description>no connection id. Kestrel and that SignalR copy have one, a new context has none.</description></item>
    /// </list>
    /// Code that copies a caller's headers into a new context by hand would pass. Do not do that.
    /// </summary>
    private static bool IsMadeByOurCode(HttpContext httpContext)
        => httpContext.Connection?.RemoteIpAddress == null
            && string.IsNullOrEmpty(httpContext.Connection?.Id)
            && httpContext.Features?.Get<IHttpRequestFeature>()?.GetType() == typeof(HttpRequestFeature);

    private static string? FirstAddress(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        foreach (var entry in headerValue.Split(','))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length > 0)
                return IsAddress(trimmed, out var address) ? address!.ToString() : null;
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
                return address!.ToString();
            lastTrusted = address!.ToString();
        }

        return lastTrusted;
    }

    /// <summary>
    /// A full IPv4 (four parts) or IPv6 address, optionally with a port (<c>203.0.113.9:443</c>,
    /// <c>[2001:db8::1]:443</c>); TryParse alone also accepts "1" or "10.32". Callers record
    /// <paramref name="address"/>.ToString(), never the raw text, so <c>010.0.0.1</c> (octal) is stored as 8.0.0.1.
    /// </summary>
    private static bool IsAddress(string value, out IPAddress? address)
    {
        address = null;
        var host = HostPart(value);
        if (host == null || host.Length > MaxAddressLength || !IPAddress.TryParse(host, out var parsed))
            return false;
        if (parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && host.Split('.').Length != 4)
            return false;
        address = parsed;
        return true;
    }

    /// <summary>The address part of <c>host</c>, <c>host:port</c> or <c>[host]:port</c>; null when the port is not a port.</summary>
    private static string? HostPart(string value)
    {
        if (value.StartsWith('['))
        {
            var end = value.IndexOf(']');
            if (end < 0)
                return null;
            var rest = value.Substring(end + 1);
            return rest.Length == 0 || IsPort(rest) ? value.Substring(1, end - 1) : null;
        }

        // One colon: IPv4 with a port. Two or more: IPv6 without brackets, which cannot carry a port.
        var colon = value.IndexOf(':');
        if (colon >= 0 && colon == value.LastIndexOf(':'))
            return IsPort(value.Substring(colon)) ? value.Substring(0, colon) : null;

        return value;
    }

    /// <summary>":" and a port number from 1 to 65535.</summary>
    private static bool IsPort(string value) =>
        value.Length >= 2 && value.Length <= 6 && value[0] == ':' && value.Skip(1).All(char.IsAsciiDigit)
        && int.Parse(value.Substring(1), System.Globalization.CultureInfo.InvariantCulture) is >= 1 and <= 65535;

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

        private TrustList(IReadOnlyList<IPNetwork>? networks, IReadOnlyList<string> rejectedEntries)
        {
            Networks = networks;
            RejectedEntries = rejectedEntries;
        }

        /// <summary>No list: the legacy order (with IP validation).</summary>
        public static TrustList Legacy { get; } = new(null, Array.Empty<string>());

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
                    current ??= WarnAboutRejected(FromEnvironment(), TrustedNetworksEnvironmentVariable);
                    return current;
                }
            }
        }

        /// <summary>The trusted networks, or null for <see cref="Legacy"/>.</summary>
        public IReadOnlyList<IPNetwork>? Networks { get; }

        /// <summary>Entries that were not a valid CIDR network and were dropped (e.g. a bare address, a bad prefix such as <c>/99</c>, host bits set such as <c>10.0.32.41/19</c>, or text).</summary>
        public IReadOnlyList<string> RejectedEntries { get; }

        /// <summary>True when a list is set (even an empty one).</summary>
        public bool IsConfigured => Networks != null;

        /// <summary>Builds a list; entries that are not a CIDR network (prefix required) are dropped. Null: <see cref="Legacy"/>.</summary>
        public static TrustList FromNetworks(IEnumerable<string?>? cidrs)
        {
            if (cidrs == null)
                return Legacy;

            var networks = new List<IPNetwork>();
            var rejected = new List<string>();
            foreach (var cidr in cidrs)
            {
                if (string.IsNullOrWhiteSpace(cidr))
                    continue;
                // The prefix length must be written; IPNetwork.TryParse refuses a bad prefix or text. Host bits set
                // ("10.0.32.41/19") are refused here too: runtimes differ on them, and it is usually a typo.
                if (cidr.Contains('/') && IPNetwork.TryParse(cidr.Trim(), out var network) && !HasHostBits(cidr.Trim()))
                    networks.Add(network);
                else
                    rejected.Add(cidr.Trim());
            }

            return new TrustList(networks, rejected);
        }

        /// <summary>Reads <see cref="TrustedNetworksEnvironmentVariable"/> now, without changing the process-wide setting.</summary>
        public static TrustList FromEnvironment() =>
            FromSetting(Environment.GetEnvironmentVariable(TrustedNetworksEnvironmentVariable));

        /// <summary>Reads <see cref="TrustedNetworksKey"/> (a comma-separated string or an array); missing or blank: <see cref="Legacy"/>.</summary>
        public static TrustList FromConfiguration(IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);

            var section = configuration.GetSection(TrustedNetworksKey);
            var items = section.GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
            return items.Count > 0 ? FromNetworks(items) : FromSetting(section.Value);
        }

        /// <summary>Makes <see cref="FromConfiguration"/> the process-wide setting; dropped entries are written to standard error.</summary>
        public static void Configure(IConfiguration configuration)
        {
            var trust = WarnAboutRejected(FromConfiguration(configuration), TrustedNetworksKey);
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

        /// <summary>True when the written address has bits set after the prefix (e.g. <c>10.0.32.41/19</c>).</summary>
        private static bool HasHostBits(string cidr)
        {
            var slash = cidr.IndexOf('/');
            if (!IPAddress.TryParse(cidr.Substring(0, slash), out var address)
                || !int.TryParse(cidr.Substring(slash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
                return true;

            var bytes = address.GetAddressBytes();
            for (int bit = prefix; bit < bytes.Length * 8; bit++)
            {
                if ((bytes[bit / 8] & (0x80 >> (bit % 8))) != 0)
                    return true;
            }

            return false;
        }

        private static TrustList FromSetting(string? value) =>
            string.IsNullOrWhiteSpace(value) ? Legacy : FromNetworks(value.Split(','));

        /// <summary>A typo would otherwise trust no peer without a word; there is no logger here, so it goes to standard error.</summary>
        private static TrustList WarnAboutRejected(TrustList trust, string source)
        {
            if (trust.RejectedEntries.Count > 0)
            {
                Console.Error.WriteLine(
                    $"warn: Scrips.BaseDbContext ClientIpResolver: {source} has entries that are not CIDR networks and were ignored: " +
                    $"{string.Join(", ", trust.RejectedEntries)}. {trust.Networks?.Count ?? 0} network(s) are trusted.");
            }
            else if (trust.IsConfigured && trust.Networks!.Count == 0)
            {
                Console.Error.WriteLine(
                    $"warn: Scrips.BaseDbContext ClientIpResolver: {source} is set but holds no network, so no peer is trusted " +
                    "and every request records its TCP peer.");
            }

            return trust;
        }
    }
}
