using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Scrips.BaseDbContext;
using Xunit;

namespace Scrips.Core.Tests;

// PROD-4376: the same cases as Scrips.Common.Core ClientIpTrustTests, from the identical client-ip-vectors.json.
// Each repo pins the same SHA-256; a test cannot read the other repo, so a change to the file must change both
// copies and both constants together.
public class ClientIpResolverVectorTests
{
    // SHA-256 of client-ip-vectors.json (LF line endings). The same value is in Scrips.Common ClientIpTrustTests.
    private const string VectorsSha256 = "804766046d3f5602ee2a4bc78f65c7473fec019b4c21f181c486cd6b9d56cdcf";

    public static IEnumerable<object[]> Vectors() =>
        LoadVectors().Select(v => new object[] { v.Name });

    [Theory]
    [MemberData(nameof(Vectors))]
    public void SharedVector(string name)
    {
        var v = LoadVectors().Single(x => x.Name == name);
        var context = new DefaultHttpContext();
        if (v.Peer != null)
            context.Connection.RemoteIpAddress = IPAddress.Parse(v.Peer);
        if (v.IpAddress != null)
            context.Request.Headers["IpAddress"] = v.IpAddress;
        if (v.ForwardedFor != null)
            context.Request.Headers["X-Forwarded-For"] = v.ForwardedFor;

        var trust = v.Trusted == null ? ClientIpResolver.TrustList.Legacy : ClientIpResolver.TrustList.FromNetworks(v.Trusted);

        Assert.Equal(v.Expected, ClientIpResolver.Resolve(context, trust));
    }

    [Fact]
    public void VectorFile_IsTheSharedCopy()
        => Assert.Equal(VectorsSha256, Sha256(File.ReadAllText(VectorsPath())));

    [Fact]
    public void SpoofedHeader_FromAnOutsidePeer_IsNotRecorded()
    {
        var trust = ClientIpResolver.TrustList.FromNetworks(new[] { "10.0.32.0/19", "10.0.2.0/24" });
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("52.1.2.3");
        context.Request.Headers["IpAddress"] = "1.2.3.4";
        context.Request.Headers["X-Forwarded-For"] = "1.2.3.5";

        Assert.Equal("52.1.2.3", ClientIpResolver.Resolve(context, trust));
    }

    [Fact]
    public void FromConfiguration_ReadsAnArrayOrAString_AndBlankIsLegacy()
    {
        var array = ClientIpResolver.TrustList.FromConfiguration(Config(("ClientIp:TrustedNetworks:0", "10.0.32.0/19"), ("ClientIp:TrustedNetworks:1", "10.0.2.0/24")));
        Assert.Equal(2, array.Networks!.Count);

        var text = ClientIpResolver.TrustList.FromConfiguration(Config(("ClientIp:TrustedNetworks", " 10.244.0.0/16 ")));
        Assert.Single(text.Networks!);

        Assert.Same(ClientIpResolver.TrustList.Legacy, ClientIpResolver.TrustList.FromConfiguration(Config()));
    }

    [Fact]
    public void RejectedEntries_ListWhatWasDropped()
    {
        var trust = ClientIpResolver.TrustList.FromNetworks(new[] { "10.0.32.0/19", "10.0.2.0", " ", "not-a-network", "10.0.2.0/99", "10.0.32.41/19", "2001:db8::/32" });

        Assert.Equal(2, trust.Networks!.Count);
        Assert.Equal(new[] { "10.0.2.0", "not-a-network", "10.0.2.0/99", "10.0.32.41/19" }, trust.RejectedEntries);
        Assert.Empty(ClientIpResolver.TrustList.Legacy.RejectedEntries);
    }

    [Fact]
    public void Constants_MatchCommonCore()
    {
        Assert.Equal("ClientIp:TrustedNetworks", ClientIpResolver.TrustList.TrustedNetworksKey);
        Assert.Equal("ClientIp__TrustedNetworks", ClientIpResolver.TrustList.TrustedNetworksEnvironmentVariable);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static string Sha256(string text)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n")))).ToLowerInvariant();

    private static string VectorsPath([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "client-ip-vectors.json");

    private static List<Vector> LoadVectors()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(VectorsPath()));
        return doc.RootElement.GetProperty("cases").EnumerateArray().Select(c => new Vector(
            c.GetProperty("name").GetString()!,
            c.GetProperty("trusted").ValueKind == JsonValueKind.Null ? null : c.GetProperty("trusted").EnumerateArray().Select(e => e.GetString()).ToList(),
            Str(c, "peer"),
            Str(c, "ipAddress"),
            Str(c, "forwardedFor"),
            c.GetProperty("expected").GetString()!)).ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.GetProperty(name).ValueKind == JsonValueKind.Null ? null : e.GetProperty(name).GetString();

    private sealed record Vector(string Name, List<string?>? Trusted, string? Peer, string? IpAddress, string? ForwardedFor, string Expected);
}

/// <summary>Tests that change the process-wide setting run alone, so no other test sees it.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ClientIpGlobalSettingCollection
{
    public const string Name = "Client IP process-wide setting (not parallel)";
}

/// <summary>
/// PROD-4376: TrustList.Current, Configure and the environment variable. Each test puts the setting back to
/// Legacy (an empty configuration) and clears the variable.
/// </summary>
[Collection(ClientIpGlobalSettingCollection.Name)]
public class ClientIpResolverGlobalSettingTests
{
    [Fact]
    public void Current_WithNoSetting_IsLegacy()
    {
        Assert.True(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ClientIpResolver.TrustList.TrustedNetworksEnvironmentVariable)));
        Assert.Same(ClientIpResolver.TrustList.Legacy, ClientIpResolver.TrustList.Current);
    }

    [Fact]
    public void Configure_SetsCurrent_AndTheDefaultOverloadUsesIt()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("52.1.2.3");
        context.Request.Headers["IpAddress"] = "1.2.3.4";
        try
        {
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder()
                .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("ClientIp:TrustedNetworks", "10.0.32.0/19") })
                .Build());

            Assert.True(ClientIpResolver.TrustList.Current.IsConfigured);
            Assert.Equal("52.1.2.3", ClientIpResolver.Resolve(context));
        }
        finally
        {
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder().Build());
        }

        Assert.Same(ClientIpResolver.TrustList.Legacy, ClientIpResolver.TrustList.Current);
        Assert.Equal("1.2.3.4", ClientIpResolver.Resolve(context));
    }

    [Theory]
    [InlineData("10.0.32.0/19, 10.0.2.0", "were ignored: 10.0.2.0")]
    [InlineData(",", "holds no network")]
    public void Configure_WritesAWarning_ForADroppedEntryOrAnEmptyList(string setting, string expected)
    {
        var original = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder()
                .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("ClientIp:TrustedNetworks", setting) })
                .Build());
        }
        finally
        {
            Console.SetError(original);
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder().Build());
        }

        // The same marker Configure_WithAValidList_WritesNothing looks for, so that test can fail.
        Assert.Contains("ClientIpResolver", captured.ToString());
        Assert.Contains("ClientIp:TrustedNetworks", captured.ToString());
        Assert.Contains(expected, captured.ToString());
    }

    [Fact]
    public void Configure_WithAValidList_WritesNothing()
    {
        var original = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder()
                .AddInMemoryCollection(new[] { new KeyValuePair<string, string?>("ClientIp:TrustedNetworks", "10.0.32.0/19") })
                .Build());
        }
        finally
        {
            Console.SetError(original);
            ClientIpResolver.TrustList.Configure(new ConfigurationBuilder().Build());
        }

        // Only this class's warnings: Console.Error is process-wide, so other writers may land here too.
        Assert.DoesNotContain("ClientIpResolver", captured.ToString());
    }

    [Fact]
    public void FromEnvironment_ReadsTheVariable()
    {
        try
        {
            Environment.SetEnvironmentVariable(ClientIpResolver.TrustList.TrustedNetworksEnvironmentVariable, "10.0.32.0/19, 10.244.0.0/16");
            var trust = ClientIpResolver.TrustList.FromEnvironment();

            Assert.Equal(2, trust.Networks!.Count);
            Assert.True(trust.Trusts(IPAddress.Parse("10.244.3.17")));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ClientIpResolver.TrustList.TrustedNetworksEnvironmentVariable, null);
        }

        Assert.Same(ClientIpResolver.TrustList.Legacy, ClientIpResolver.TrustList.FromEnvironment());
    }
}
