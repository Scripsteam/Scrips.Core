using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Scrips.BaseDbContext;
using Xunit;

namespace Scrips.Core.Tests;

// PROD-3944 (ISO L-01): a later Identity release stops writing the word "empty" as the tenant of a user who has none.
// The audit list reads rows by that word, so the audit row of such a user must keep it. Synthetic ids only.
public class AuditMissingTenantTests
{
    private const string UserId = "aaaaaaaa-1111-4111-8111-000000000001";
    private const string TenantId = "bbbbbbbb-2222-4222-8222-000000000002";

    [Theory]
    [InlineData(null, "empty")]
    [InlineData("", "empty")]
    [InlineData(" ", "empty")]
    [InlineData("empty", "empty")] // what tokens carry today
    [InlineData(TenantId, TenantId)]
    public void The_audit_row_of_a_user_always_has_a_tenant(string? inToken, string expected)
        => Assert.Equal(expected, AuditedTenant(Caller(UserId, inToken)));

    [Fact]
    public void A_background_job_has_no_caller_and_keeps_no_tenant()
    {
        Assert.Null(AuditedTenant(null));
        Assert.Null(AuditedTenant(new DefaultHttpContext()));
    }

    [Fact]
    public void A_caller_without_a_user_keeps_no_tenant()
        => Assert.Null(AuditedTenant(Caller(null, null)));

    private static HttpContext Caller(string? userId, string? tenant)
    {
        var claims = new List<Claim>();
        if (userId != null) claims.Add(new Claim("sub", userId));
        if (tenant != null) claims.Add(new Claim("tenant", tenant));
        return new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")) };
    }

    private static string? AuditedTenant(HttpContext? http)
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        using var db = new ClientIpResolverTests.IpAuditContext(
            new DbContextOptionsBuilder<ClientIpResolverTests.IpAuditContext>().UseSqlite(connection).Options);
        db.Database.EnsureCreated();
        db.Rows.Add(new ClientIpResolverTests.IpAuditRow { Name = "Room 2" });

        return Assert.Single(AuditLoggingHelper.DetectChanges(db.ChangeTracker, new HttpContextAccessor { HttpContext = http })).Tenant;
    }
}
