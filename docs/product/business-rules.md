# Scrips.Core — Business Rules & Invariants

**Scope:** The rules, constraints, and invariants that Scrips.Core enforces on every microservice that consumes it.
**Last verified:** 2026-04-17 against commit `cc112c6`.

Every rule below is traced to a code location. Rules that are clearly implied but not explicitly written in code are tagged `[INFERRED]`.

---

## 1. Audit rules (enforced at DB-context level)

### R1. Every `SaveChanges()` / `SaveChangesAsync()` on an auditable context attempts to publish a `SaveAudit` event
`[CONFIRMED — Scrips.BaseDbContext/AuditableBaseDbContext.cs:23-64; AuditableMultiTenantBaseDbContext.cs:31-72]`
Services that inherit from `AuditableBaseDbContext` or `AuditableMultiTenantBaseDbContext` cannot save data without the audit publish attempt running — it is wired into the overridden `SaveChanges` / `SaveChangesAsync` methods. Consumers can cause the publish to *fail* (e.g. if Dapr is down), but they cannot bypass the attempt short of bypassing `SaveChanges` entirely.

### R2. Audit publish retries 3 times with exponential backoff (1s, 2s, 4s)
`[CONFIRMED — AuditableBaseDbContext.cs:66-93; AuditableMultiTenantBaseDbContext.cs:74-101]`
If `_daprClient.PublishEventAsync("pubsub", "SaveAudit", changes)` throws, the code retries up to `MaxRetries = 3` with `Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)))`. On final failure it logs the full audit payload as JSON via `Log.Error` for recovery from log aggregation.

### R3. Audit payload includes entity name, user ID, tenant, IP, action type, old values, new values, and primary keys
`[CONFIRMED — Scrips.BaseDbContext/AuditLoggingHelper.cs:13-87; Scrips.Core/Models/Audit/LogAudit.cs]`
The `AuditLoggingHelper.DetectChanges` method reads `ChangeTracker.Entries()`, pulls `sub` (user id) and `tenant` from the current `HttpContext.User` claims, reads `ipaddress` from request headers, and records `AuditActionType` (Added / Updated / Deleted). The `LogAudit` class defines the exact shape of the published event.

### R4. Audit records themselves are never audited (no recursion)
`[CONFIRMED — AuditLoggingHelper.cs:17]`
`ChangeTracker.Entries().Where(x => ... && x.Entity is not LogAudit)` explicitly excludes audit entities from being audit targets.

### R5. Properties marked `[MaskValueAudit]` are replaced with `"*"` in audit records
`[CONFIRMED — Scrips.BaseDbContext/MaskValueAuditAttribute.cs; AuditLoggingHelper.cs:42-44, 56, 60, 67-68]`
Both `OldValues` and `NewValues` substitute `"*"` (the `maskedValue` constant) for any property whose `PropertyInfo` carries the `MaskValueAuditAttribute`. This is the mechanism meant to keep sensitive values (passwords, PHI fields) out of the audit log.

### R6. Only meaningful property changes are recorded on Update
`[CONFIRMED — AuditLoggingHelper.cs:62-69]`
For `EntityState.Modified` the helper checks `prop.IsModified` AND `!prop.OriginalValue.Equals(prop.CurrentValue)` before recording the change. Pure no-op updates do not generate audit entries. `[INFERRED]` This matters for noisy write-through code paths where EF marks properties modified without an actual value change.

### R7. Entries with no recorded changes are dropped from the audit batch
`[CONFIRMED — AuditLoggingHelper.cs:80-81]`
`if (entry.AuditActionType == 0) continue;` — default action type is never published.

---

## 2. Entity / domain rules

### R8. Every `BaseEntity` has a GUID `Id` generated via `NewId.Next().ToGuid()` at construction
`[CONFIRMED — Scrips.Core.Domain/Common/Contracts/BaseEntity.cs:8]`
Uses MassTransit's `NewId` (sequential GUIDs) so that `Id`s are DB-friendly. Consumers cannot pick their own IDs by default — they'd have to override the protected setter.

### R9. Every `AuditableEntity` stamps `CreatedOn` and `UpdatedOn` to `DateTime.UtcNow` at construction
`[CONFIRMED — Scrips.Core.Domain/Common/Contracts/AuditableEntity.cs:14-18]`
`AuditableEntity` also inherits `ISoftDelete` (`IsArchived`). The `CreatedOn` setter is private — consumers cannot rewrite creation timestamps once the entity is instantiated.

### R10. `AuditableEntity` also carries `CreatedBy` and `UpdatedBy` (Guid user IDs)
`[CONFIRMED — AuditableEntity.cs:9-12; IAuditableEntity.cs:4-8]`
These are public settable, so consumers must populate them — the library does not wire `CurrentUser.GetUserId()` into save automatically. `[INFERRED]` That is a gap: audit stamping is opt-in for the creator, whereas the change log (R1–R7) is mandatory.

### R11. Soft-delete contract is `ISoftDelete.IsArchived`
`[CONFIRMED — Scrips.Core.Domain/Common/Contracts/ISoftDelete.cs]`
This is the single library-wide convention for "deleted but retained". `AuditableEntity` implements it by default.

### R12. Entities can emit domain events via `BaseEntity.DomainEvents`
`[CONFIRMED — BaseEntity.cs:14-16; Scrips.Core.Domain/Common/Events/EntityCreatedEvent.cs, EntityUpdatedEvent.cs, EntityDeletedEvent.cs]`
`DomainEvents` is `[NotMapped]` so EF ignores it. Consumers push events onto the entity, and a separate dispatcher is expected to pull them off (dispatcher is NOT in this library).

---

## 3. Multi-tenancy rules

### R13. Multi-tenant services MUST inherit from `AuditableMultiTenantBaseDbContext`, which extends Finbuckle's `MultiTenantDbContext`
`[CONFIRMED — AuditableMultiTenantBaseDbContext.cs:11]`
Finbuckle's `MultiTenantDbContext` applies global query filters based on `ITenantInfo`. By inheriting from it, services get tenant isolation "for free" on any entity implementing `IMultiTenant` (Finbuckle's interface). `[INFERRED]` Services that choose `AuditableBaseDbContext` instead get auditing but NOT tenant isolation — that choice must be deliberate.

### R14. The tenant identifier in JWT is the string claim `"tenant"`
`[CONFIRMED — Scrips.Core/Shared/Multitenancy/MultitenancyConstants.cs:5; Scrips.Core/Shared/Authorization/ScripsClaims.cs:5; AuditLoggingHelper.cs:21]`
`MultitenancyConstants.TenantIdName = "tenant"`; `ScripsClaims.Tenant = "tenant"`; the audit helper reads `User.FindFirst("tenant")?.Value`. Changing that claim name would break audit + tenant resolution in every consumer.

### R15. Slot-search requests now require `OrganizationId` for tenant isolation
`[CONFIRMED — Scrips.Core/Models/Scheduling/SlotsRequest.cs:51; commit 3b7390b; SND-325]`
Added in the 60-day window. Downstream gRPC request messages in `AppointmentManagement.proto` also carry `organizationId`. `[INFERRED]` This is a tightening of tenant isolation at the request-contract level — consumers that omit it will send a default (zero) GUID.

---

## 4. Authorization / claims rules

### R16. Standard claim names are centralized in `ScripsClaims`
`[CONFIRMED — Scrips.Core/Shared/Authorization/ScripsClaims.cs]`
`tenant`, `fullName`, `permission`, `image_url`, `ipAddress`, `exp`, `orgRoles`, `orgId`. Services should read claims only via these constants (and via `ClaimsPrincipalExtensions`). `[INFERRED — enforcement is convention, not compiler-checked]`

### R17. Permission names follow the pattern `Permissions.{Resource}.{Action}`
`[CONFIRMED — Scrips.Core/Shared/Authorization/ScripsPermissions.cs:37]`
`ScripsPermission.NameFor(action, resource) => $"Permissions.{resource}.{action}"`. Consumers adding new permissions should use this helper to keep the namespace consistent.

### R18. The library ships exactly three root-tenant-level permissions (View / Create / Update Tenants)
`[CONFIRMED — ScripsPermissions.cs:21-26]`
All three are marked `IsRoot: true`. Consumer services layer their own permissions on top; Scrips.Core itself only enforces the tenant-admin surface.

### R19. `CurrentUser` is single-assignment per scope
`[CONFIRMED — Scrips.Infrastructure/Auth/CurrentUser.cs:41-59]`
`SetCurrentUser` and `SetCurrentUserId` throw if called twice. Prevents a request handler from rewriting the authenticated principal mid-scope.

---

## 5. Event topic rules

### R20. All Dapr pub/sub topic names are centralized in `Scrips.Core/Topics.cs`
`[CONFIRMED — Scrips.Core/Topics.cs]`
Topics currently defined: `TenantCreated`, `DoctorCreated`, `OrganizationCreated`, `OrganizationV1Created`, `OrganizationV1Updated`, `PracticeCreated`, `PracticeUpdated`, `PracticeActiveArchive`, `OrganizationSettingsCreated`, `OrganizationSettingsUpdated`. The `SaveAudit` topic is used by the audit contexts but is a string literal (`"SaveAudit"`), not listed in `Topics.cs`. `[CONFIRMED — AuditableBaseDbContext.cs:74]` `[INFERRED]` That's a minor inconsistency — the audit topic should probably be a `Topics` constant for the same reason the others are.

---

## 6. Contract-surface rules

### R21. All inter-service HTTP calls go through Refit interfaces in `Scrips.Core/HttpApiClients/`
`[CONFIRMED — 11 files: IBillingApi, IEmailSenderApi, IIdentityApi, IMasterApi, INotificationsApi, IOrganizationApi, IPatientApi, IPersonApi, IPracticeApi, IProviderApi, ISchedulingApi]`
The library is the single source of truth for these contracts. Services that hand-roll their own `HttpClient` calls bypass the type-checked surface. `[INFERRED]`

### R22. All inter-service gRPC calls go through proto files in `Scrips.Core/Protos/`
`[CONFIRMED — 10 proto files; `Scrips.Core.csproj` declares each with `GrpcServices="Client"`]`
Clients are generated — servers are implemented in the consuming services.

---

## 7. Deliberate library-level contracts (non-obvious)

### R23. `SaveChanges()` (sync) is intentionally sync-over-async for audit publishing
`[CONFIRMED — AuditableBaseDbContext.cs:42-56; AuditableMultiTenantBaseDbContext.cs:50-72; commit 252e6a8]`
Inline comment: *"Intentional sync-over-async: DaprClient.PublishEventAsync is the only API available for publishing audit events, and SaveChanges() must remain synchronous per the DbContext contract. Task.Run avoids deadlocking the calling SynchronizationContext. This is required for NABIDH audit trail compliance — every entity change must be published before the save completes. Reviewed and approved in SND-331 / SND-386."* Consumers that encounter this pattern should not "fix" it without understanding the NABIDH constraint.

### R24. Dapr is pinned at 1.17.0 and Microsoft.Extensions.* at 10.0.2 deliberately
`[CONFIRMED — Scrips.BaseDbContext/Scrips.BaseDbContext.csproj; commits 852a221, 99ad97d, 598a2f4, c22643c]`
`System.Text.Json`, `System.IO.Pipelines`, `System.Threading.Channels`, and `Configuration.UserSecrets` were deliberately kept on the 8.x line to avoid pulling in the System.Text.Json 10.x dependency chain. Consumers should not unilaterally bump these packages.
