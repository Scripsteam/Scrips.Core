using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Scrips.BaseDbContext;
using Xunit;

namespace Scrips.Core.Tests;

// PROD-4181: the audit trail resolves the caller IP server-side, in the same order as Scrips.Common.Core
// ClientIpExtensions.GetClientIpAddress. RFC 5737 documentation addresses only.
public class ClientIpResolverTests
{
    private static DefaultHttpContext Context(string? ipHeader = null, string? forwardedFor = null, string? remote = null)
    {
        var context = new DefaultHttpContext();
        if (ipHeader != null) context.Request.Headers["IpAddress"] = ipHeader;
        if (forwardedFor != null) context.Request.Headers["X-Forwarded-For"] = forwardedFor;
        if (remote != null) context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        return context;
    }

    [Fact]
    public void Prefers_the_IpAddress_header()
        => Assert.Equal("198.51.100.7", ClientIpResolver.Resolve(Context("198.51.100.7", "203.0.113.9", "192.0.2.1")));

    [Fact]
    public void Reads_a_lowercase_ipaddress_header()
    {
        var context = new DefaultHttpContext();
        context.Request.Headers["ipaddress"] = "198.51.100.7";
        Assert.Equal("198.51.100.7", ClientIpResolver.Resolve(context));
    }

    [Fact]
    public void Without_the_header_uses_the_first_forwarded_for_entry()
        => Assert.Equal("203.0.113.9", ClientIpResolver.Resolve(Context(forwardedFor: " 203.0.113.9 , 10.0.0.1", remote: "192.0.2.1")));

    [Fact]
    public void A_blank_header_falls_through()
        => Assert.Equal("203.0.113.9", ClientIpResolver.Resolve(Context("  ", "203.0.113.9")));

    [Fact]
    public void Then_the_remote_address()
        => Assert.Equal("192.0.2.1", ClientIpResolver.Resolve(Context(remote: "192.0.2.1")));

    [Fact]
    public void Never_null_or_empty()
    {
        Assert.Equal("0.0.0.0", ClientIpResolver.Resolve(new DefaultHttpContext()));
        Assert.Equal("0.0.0.0", ClientIpResolver.Resolve(null));
    }

    [Fact]
    public void The_audit_helper_records_the_forwarded_ip_without_the_header()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var db = new IpAuditContext(new DbContextOptionsBuilder<IpAuditContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Rows.Add(new IpAuditRow { Name = "Room 2" });

        var accessor = new HttpContextAccessor { HttpContext = Context(forwardedFor: "203.0.113.9, 10.0.0.1") };
        var logs = AuditLoggingHelper.DetectChanges(db.ChangeTracker, accessor);

        Assert.Equal("203.0.113.9", Assert.Single(logs).Ip);
    }

    public class IpAuditRow
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    public class IpAuditContext(DbContextOptions<IpAuditContext> options) : DbContext(options)
    {
        public DbSet<IpAuditRow> Rows => Set<IpAuditRow>();
    }
}
