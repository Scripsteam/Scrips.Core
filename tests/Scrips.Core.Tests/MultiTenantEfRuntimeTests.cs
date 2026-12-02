using Ardalis.Specification.EntityFrameworkCore;
using Dapr.Client;
using Finbuckle.MultiTenant;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Scrips.BaseDbContext;
using Scrips.BaseDbContext.Outbox;
using Scrips.Core.Application.Common.Specification;
using Scrips.Core.Domain.Common.Contracts;
using Xunit;

namespace Scrips.Core.Tests;

// PROD-3975: the same tests run on net8.0 (EF Core 8.0.11) and net10.0 (EF Core 10.0.15).
// Synthetic data only. SQLite in-memory; no services, no secrets, no network.

[MultiTenant]
public class ClinicNote : AuditableEntity, IAggregateRoot
{
    public string Title { get; set; } = string.Empty;
}

public class TestTenantDbContext : AuditableMultiTenantBaseDbContext
{
    public TestTenantDbContext(ITenantInfo tenantInfo, DbContextOptions options, IHttpContextAccessor accessor, DaprClient daprClient)
        : base(tenantInfo, options, accessor, daprClient)
    {
    }

    // [MultiTenant] on ClinicNote: Finbuckle's MultiTenantDbContext adds the TenantId shadow property and query filter.
    public DbSet<ClinicNote> Notes => Set<ClinicNote>();
}

public sealed class MultiTenantEfRuntimeTests : IDisposable
{
    private static readonly TenantInfo TenantA = new() { Id = "tenant-a", Identifier = "tenant-a", Name = "Tenant A" };
    private static readonly TenantInfo TenantB = new() { Id = "tenant-b", Identifier = "tenant-b", Name = "Tenant B" };

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<TestTenantDbContext> _options;
    private readonly DaprClient _dapr;

    static MultiTenantEfRuntimeTests()
    {
        // Real public wiring: Audit:UseOutbox=true puts audit rows in the OutboxMessages table
        // inside the same SaveChanges, so no Dapr sidecar is needed.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Audit:UseOutbox"] = "true" })
            .Build();
        new ServiceCollection().AddAuditOutbox<TestTenantDbContext>(config);
    }

    public MultiTenantEfRuntimeTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<TestTenantDbContext>().UseSqlite(_connection).Options;
        // Built, never called: the outbox path does not publish.
        _dapr = new DaprClientBuilder().Build();

        using var ctx = NewContext(TenantA);
        ctx.Database.EnsureCreated();
    }

    private TestTenantDbContext NewContext(TenantInfo tenant) =>
        new(tenant, _options, new HttpContextAccessor(), _dapr);

    private async Task SeedAsync()
    {
        await using (var a = NewContext(TenantA))
        {
            a.Notes.AddRange(new ClinicNote { Title = "Follow-up plan" }, new ClinicNote { Title = "Lab review" });
            await a.SaveChangesAsync();
        }

        await using (var b = NewContext(TenantB))
        {
            b.Notes.Add(new ClinicNote { Title = "Discharge summary" });
            await b.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Tenant_query_filter_returns_only_current_tenant_rows()
    {
        await SeedAsync();

        await using var a = NewContext(TenantA);
        await using var b = NewContext(TenantB);

        var aTitles = await a.Notes.Select(n => n.Title).OrderBy(t => t).ToListAsync();
        var bTitles = await b.Notes.Select(n => n.Title).ToListAsync();

        Assert.Equal(new[] { "Follow-up plan", "Lab review" }, aTitles);
        Assert.Equal(new[] { "Discharge summary" }, bTitles);
        Assert.Equal(3, await a.Notes.IgnoreQueryFilters().CountAsync());

        // Finbuckle stamped the shadow TenantId on insert.
        var stamped = await a.Notes.IgnoreQueryFilters()
            .Select(n => EF.Property<string>(n, "TenantId")).Distinct().OrderBy(t => t).ToListAsync();
        Assert.Equal(new[] { "tenant-a", "tenant-b" }, stamped);

        // The audit outbox row was written in the same SaveChanges, per tenant.
        var outboxTenants = await a.Set<OutboxMessage>().Select(m => m.TenantId).OrderBy(t => t).ToListAsync();
        Assert.Equal(new string?[] { "tenant-a", "tenant-b" }, outboxTenants);
    }

    [Fact]
    public async Task Ardalis_specification_runs_inside_the_tenant_filter()
    {
        await SeedAsync();

        var spec = new AuditableEntitiesByCreatedOnBetweenSpec<ClinicNote>(DateTime.UtcNow.AddHours(-1), DateTime.UtcNow.AddHours(1));

        await using var a = NewContext(TenantA);
        var aRows = await a.Notes.WithSpecification(spec).ToListAsync();
        Assert.Equal(2, aRows.Count);

        var none = new AuditableEntitiesByCreatedOnBetweenSpec<ClinicNote>(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(-1));
        Assert.Empty(await a.Notes.WithSpecification(none).ToListAsync());
    }

    public void Dispose()
    {
        _dapr.Dispose();
        _connection.Dispose();
    }
}
