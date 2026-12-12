using Microsoft.AspNetCore.Http;

namespace Scrips.BaseDbContext;

/// <summary>
/// PROD-4181: the caller's IP for the audit trail, resolved server-side.
/// <para>
/// Browsers stop sending the <c>IpAddress</c> header (they looked their IP up from an Azure Function whose key shipped
/// in the bundle). Reading only that header would leave every audit row without an IP. This is the same order as
/// <c>Scrips.Common.Core</c> <c>ClientIpExtensions.GetClientIpAddress</c> (PROD-2453). Scrips.Core does not reference
/// Common.Core, so the order is kept here too: keep the two in step.
/// </para>
/// </summary>
public static class ClientIpResolver
{
    /// <summary>Header the apps and the gRPC server hop send. Header names are case-insensitive.</summary>
    public const string ClientIpHeaderName = "IpAddress";

    /// <summary>Proxy header set by the ingress. The left-most entry is the client.</summary>
    public const string ForwardedForHeaderName = "X-Forwarded-For";

    /// <summary>Returned when nothing resolves. Never null or empty.</summary>
    public const string UnknownIpAddress = "0.0.0.0";

    /// <summary>
    /// In order: the <c>IpAddress</c> header (non-blank), the first <c>X-Forwarded-For</c> entry,
    /// <c>Connection.RemoteIpAddress</c>, then <see cref="UnknownIpAddress"/>.
    /// </summary>
    public static string Resolve(HttpContext? httpContext)
    {
        if (httpContext == null)
            return UnknownIpAddress;

        var headerIp = FirstNonBlankEntry(httpContext.Request?.Headers[ClientIpHeaderName].ToString());
        if (headerIp != null)
            return headerIp;

        var forwardedIp = FirstNonBlankEntry(httpContext.Request?.Headers[ForwardedForHeaderName].ToString());
        if (forwardedIp != null)
            return forwardedIp;

        var remoteIp = httpContext.Connection?.RemoteIpAddress?.ToString();
        if (!string.IsNullOrWhiteSpace(remoteIp))
            return remoteIp.Trim();

        return UnknownIpAddress;
    }

    private static string? FirstNonBlankEntry(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
            return null;

        foreach (var entry in headerValue.Split(','))
        {
            var trimmed = entry.Trim();
            if (trimmed.Length > 0)
                return trimmed;
        }

        return null;
    }
}
