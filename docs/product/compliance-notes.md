# Scrips.Core — Compliance Notes (NABIDH / Malaffi / HIPAA)

**Scope:** Which NABIDH, Malaffi, and HIPAA requirements does this library concretely support, and where is the code that backs each claim.
**Last verified:** 2026-04-17 against commit `cc112c6`.

Confidence tags are strict:
- `[CONFIRMED]` — exact file path + line that implements the claim
- `[NEEDS HUMAN REVIEW]` — the mechanism exists but mapping it to a specific regulatory clause requires a compliance officer

---

## 1. Audit trail (change tracking)

**Claim:** Every entity change in a consumer service is captured and published to a central audit topic.

`[CONFIRMED — Scrips.BaseDbContext/AuditableBaseDbContext.cs:23-93 and AuditableMultiTenantBaseDbContext.cs:31-101]`
Both overridden `SaveChanges` / `SaveChangesAsync` methods call `AuditLoggingHelper.DetectChanges(...)` and publish a `LogAudit` batch to Dapr topic `SaveAudit` with 3-retry exponential backoff.

**Claim:** The code is explicitly written to meet a NABIDH audit-trail requirement.

`[CONFIRMED — AuditableBaseDbContext.cs:42-46 (inline comment) and AuditableMultiTenantBaseDbContext.cs:50-54]`
The inline code comment reads, verbatim: *"This is required for NABIDH audit trail compliance — every entity change must be published before the save completes. Reviewed and approved in SND-331 / SND-386."* That is the only explicit NABIDH reference in the source code.

**Claim:** Audit records include actor, tenant, IP, entity, action, old values, new values.

`[CONFIRMED — Scrips.BaseDbContext/AuditLoggingHelper.cs:13-87 and Scrips.Core/Models/Audit/LogAudit.cs]`
`LogAudit` fields: `Id`, `Timestamp`, `Tenant`, `User`, `Ip`, `Entity`, `Action`, `KeyValue`, `OldValue`, `NewValue`. Actor comes from JWT `sub` claim; tenant from JWT `tenant` claim; IP from request header `ipaddress`.

**Which exact HIPAA clause does this satisfy?**
`[NEEDS HUMAN REVIEW]` — HIPAA §164.312(b) (Audit controls) is the most likely match, but binding this mechanism to a specific regulatory clause is a compliance-officer call, not an engineering one.

---

## 2. Multi-tenant isolation

**Claim:** Tenant isolation is enforced at the database-context level, not at the query level in consumer code.

`[CONFIRMED — Scrips.BaseDbContext/AuditableMultiTenantBaseDbContext.cs:11]`
`AuditableMultiTenantBaseDbContext` extends Finbuckle's `MultiTenantDbContext`, which applies global query filters based on an injected `ITenantInfo`. Any entity that implements Finbuckle's `IMultiTenant` interface is automatically scoped to the current tenant on every query.

**Claim:** The tenant identifier comes from a signed JWT claim, not from user-supplied request data.

`[CONFIRMED — Scrips.Core/Shared/Multitenancy/MultitenancyConstants.cs; Scrips.Core/Shared/Authorization/ScripsClaims.cs:5; AuditLoggingHelper.cs:21; Scrips.Core/Shared/Authorization/ClaimsPrincipalExtensions.cs:11-12]`
`MultitenancyConstants.TenantIdName = "tenant"`. Claim extraction goes through `ClaimsPrincipal.GetTenant()`, which reads the `"tenant"` claim from the authenticated principal.

**Claim:** The slot-search request now requires an explicit `OrganizationId` on the request DTO, tightening tenant isolation on a previously permissive surface.

`[CONFIRMED — Scrips.Core/Models/Scheduling/SlotsRequest.cs:51; Scrips.Core/Protos/AppointmentManagement.proto (organizationId added to multiple messages); commit 3b7390b; Jira SND-325]`
Change added in the 60-day window.

**Which exact HIPAA clause does this satisfy?**
`[NEEDS HUMAN REVIEW]` — HIPAA §164.312(a)(1) (Access control) and the "minimum necessary" rule §164.502(b) are the likely regulatory anchors, but the mapping is a compliance-officer call.

---

## 3. PHI masking in audit logs

**Claim:** Fields marked `[MaskValueAudit]` are replaced with `"*"` before the audit payload is published.

`[CONFIRMED — Scrips.BaseDbContext/MaskValueAuditAttribute.cs; AuditLoggingHelper.cs:42-44, 56, 60, 67-68]`
`AuditLoggingHelper` reads `PropertyInfo.GetCustomAttribute<MaskValueAuditAttribute>()` for each tracked property; if present, the attribute substitutes the `maskedValue` constant (`"*"`) into `OldValues` / `NewValues`.

**Known limitation (from code):** The library only ships the attribute. It does **not** enforce that any particular entity or property carries the attribute. PHI-masking correctness depends on consumer services annotating their own PHI fields.
`[CONFIRMED — no scanning / reflection enforcement exists in `Scrips.BaseDbContext/` beyond the per-property check]`
`[INFERRED]` A property that *should* be masked but isn't annotated will appear in cleartext in the audit payload.

---

## 4. Authentication claims / access control model

**Claim:** The library defines the JWT claim vocabulary used across the platform.

`[CONFIRMED — Scrips.Core/Shared/Authorization/ScripsClaims.cs]`
Claims: `tenant`, `fullName`, `permission`, `image_url`, `ipAddress`, `exp`, `orgRoles`, `orgId`.

**Claim:** The library ships helper extensions for extracting those claims safely.

`[CONFIRMED — Scrips.Core/Shared/Authorization/ClaimsPrincipalExtensions.cs]`
`GetEmail`, `GetTenant`, `GetFullName`, `GetFirstName`, `GetSurname`, `GetPhoneNumber`, `GetUserId`, `GetImageUrl`, `GetExpiration`. Throws `ArgumentNullException` on null principal.

**Claim:** A `CurrentUser` primitive enforces single-assignment of identity per request scope.

`[CONFIRMED — Scrips.Infrastructure/Auth/CurrentUser.cs:41-59]`
Both `SetCurrentUser` and `SetCurrentUserId` throw if called when already initialized — this prevents identity re-assignment mid-request.

**Does the library implement role-based access control end-to-end?**
`[NEEDS HUMAN REVIEW]` — the library defines the *vocabulary* (claim names, permission naming pattern `Permissions.{Resource}.{Action}` in `ScripsPermissions.cs:37`). It ships only three root-tenant permissions (`View/Create/Update Tenants`). End-to-end RBAC enforcement (authorization policies, role-to-permission mapping) happens in the consuming services, which are outside this repo.

---

## 5. Encryption at rest / in transit

**Encryption at rest:**
`[NEEDS HUMAN REVIEW]` — No encryption-at-rest helpers exist in Scrips.Core. The library uses `Microsoft.Data.SqlClient` (see `Scrips.BaseDbContext.csproj`), so encryption-at-rest is a SQL Server / hosting configuration concern, not a code concern. No `*Encrypt*`, `*Cipher*`, or `KeyVault` references found in the library.

**Encryption in transit:**
`[NEEDS HUMAN REVIEW]` — HTTP clients use Refit (`Scrips.Core/HttpApiClients/`) and gRPC clients are generated from `*.proto` files; TLS is the transport concern of the runtime environment (API gateway, service mesh), not of the library.

---

## 6. NABIDH integration surface

**Claim:** Practice-level entities carry a `NabidhAssigningAuthority` identifier.

`[CONFIRMED — Scrips.Core/Models/Practice/PracticeSetupDetails.cs:18 and Scrips.Core/Models/Scheduling/PracticeResponse.cs:60]`
This is the only explicit NABIDH data element surfaced in the library (outside the audit-trail code comment cited in section 1). `[INFERRED]` It's a reference field that consuming services (Practice, Scheduling) use to tag practices with their NABIDH-assigned identifier. The library does not itself call NABIDH APIs.

---

## 7. Malaffi integration

`[NEEDS HUMAN REVIEW]` — No explicit Malaffi references exist anywhere in the library source (confirmed by repo-wide grep on the 60-day snapshot). If Malaffi compliance is expected, the integration points live outside this library. `[CONFIRMED — no matches for "Malaffi" or "malaffi" in any .cs file]`

---

## 8. Breach notification, data retention, minimum-necessary

`[NEEDS HUMAN REVIEW]` — No code in Scrips.Core implements:
- Automated breach detection
- PHI retention / TTL policies
- "Minimum necessary" field filtering
- Audit-log tamper evidence (no hash chaining or signing on `LogAudit`)

The `LogAudit` record shape and publishing mechanism are in place (section 1), but downstream retention, tamper-evidence, and alerting are consumer / platform concerns. The existing technical-debt inventory (`docs/cursor/09-technical-debt-inventory.md`) also calls out these gaps.

---

## Summary — what Scrips.Core actually gives you, compliance-wise

| Capability | Status | Evidence |
|---|---|---|
| Automatic DB change audit | `[CONFIRMED]` | `AuditableBaseDbContext.cs:23-93` |
| Audit publish with retry + fallback | `[CONFIRMED]` | `AuditableBaseDbContext.cs:66-93` |
| PHI masking attribute (opt-in) | `[CONFIRMED]` | `MaskValueAuditAttribute.cs`, `AuditLoggingHelper.cs:42-44` |
| Multi-tenant isolation (global query filters) | `[CONFIRMED]` | `AuditableMultiTenantBaseDbContext.cs:11` |
| JWT claim model | `[CONFIRMED]` | `ScripsClaims.cs`, `ClaimsPrincipalExtensions.cs` |
| Single-assignment CurrentUser | `[CONFIRMED]` | `CurrentUser.cs:41-59` |
| NABIDH audit-trail alignment (per code comment) | `[CONFIRMED]` | `AuditableBaseDbContext.cs:42-46` |
| NABIDH assigning authority field | `[CONFIRMED]` | `PracticeSetupDetails.cs:18` |
| Specific HIPAA clause mapping | `[NEEDS HUMAN REVIEW]` | Compliance-officer call |
| Malaffi integration | `[NEEDS HUMAN REVIEW]` | Not present in this library |
| Encryption at rest | `[NEEDS HUMAN REVIEW]` | Hosting concern |
| PHI retention / TTL | `[NEEDS HUMAN REVIEW]` | Not implemented here |
| Tamper-evident audit log | `[NEEDS HUMAN REVIEW]` | Not implemented here |
