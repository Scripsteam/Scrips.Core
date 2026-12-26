using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.IdentityModel.JsonWebTokens;
using Scrips.BaseDbContext.Entities;
using Scrips.Core.Models.Audit;
using System.Reflection;

namespace Scrips.BaseDbContext;

public class AuditLoggingHelper
{
    public static List<LogAudit> DetectChanges(ChangeTracker changeTracker, IHttpContextAccessor httpContextAccessor)
    {
        // Get all changed records excluding Audit records themselves
        var changes = changeTracker.Entries()
                .Where(x => x.State != EntityState.Unchanged && x.State != EntityState.Detached && x.Entity is not LogAudit).ToList();

        // Get the user and other related identities, preferred to have an extension methods like GetUserId(), GetTenantId(), ...
        string? user = httpContextAccessor?.HttpContext?.User?.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        string? tenant = httpContextAccessor?.HttpContext?.User?.FindFirst("tenant")?.Value;

        // PROD-3944: the audit list reads the rows of a user without a tenant by the word "empty". Keep writing it when the
        // token no longer carries it. A background job has no user, so its rows stay without a tenant, as before.
        if (!string.IsNullOrWhiteSpace(user) && string.IsNullOrWhiteSpace(tenant))
            tenant = "empty";

        // PROD-4181: resolved server-side (IpAddress header, then X-Forwarded-For, then the remote address).
        var ip = ClientIpResolver.Resolve(httpContextAccessor?.HttpContext);

        // list of logs to be saved
        var logs = new List<LogAudit>();
        const string maskedValue = "*"; // default value to save instead of masked
        bool maskValue = false;

        foreach (var change in changes)
        {
            var entry = new AuditEntityEntry();
            if (user is not null) // will there be changes without user like signup!?
            {
                // MUST NOT throw. This runs inside SaveChanges, and on the audit-outbox path
                // the caller deliberately does not swallow (data + audit commit atomically) —
                // so a malformed claim here aborts the business write, not just the audit.
                // A `sub` claim is not guaranteed to be a GUID: machine-to-machine principals
                // carry a client id. Keep the raw value rather than discarding attribution.
                if (Guid.TryParse(user, out var userId))
                    entry.User = userId;
                else
                    entry.UserRaw = user;
            }

            entry.Entity = change.Entity.GetType().Name;
            entry.Ip = ip;
            entry.Tenant = tenant;

            foreach (var prop in change.Properties)
            {
                maskValue = false;
                if (prop.Metadata.PropertyInfo != null && prop.Metadata.PropertyInfo.GetCustomAttribute<MaskValueAuditAttribute>() is not null)
                    maskValue = true;

                if (prop.Metadata.IsPrimaryKey())
                {
                    entry.KeyValues[prop.Metadata.Name] = prop.CurrentValue ?? string.Empty;
                }
                else
                {
                    switch (change.State)
                    {
                        case EntityState.Deleted:
                            entry.AuditActionType = AuditActionType.Deleted;
                            entry.OldValues[prop.Metadata.Name] = maskValue ? maskedValue : prop.OriginalValue ?? string.Empty;
                            break;
                        case EntityState.Added:
                            entry.AuditActionType = AuditActionType.Added;
                            entry.NewValues[prop.Metadata.Name] = maskValue ? maskedValue : prop.CurrentValue ?? string.Empty;
                            break;
                        case EntityState.Modified:
                            if (prop.IsModified && ((prop.OriginalValue != null && !prop.OriginalValue.Equals(prop.CurrentValue))
                                                                || (prop.CurrentValue != null && !prop.CurrentValue.Equals(prop.OriginalValue))))
                            {
                                entry.AuditActionType = AuditActionType.Updated;
                                entry.OldValues[prop.Metadata.Name] = maskValue ? maskedValue : prop.OriginalValue ?? string.Empty;
                                entry.NewValues[prop.Metadata.Name] = maskValue ? maskedValue : prop.CurrentValue ?? string.Empty;
                            }

                            break;
                        case EntityState.Detached:
                            break;
                        case EntityState.Unchanged:
                            break;
                    }
                }
            }

            if (entry.AuditActionType == 0)
                continue;

            logs.Add(entry.ToLogAudit());
        }

        return logs;
    }
}
