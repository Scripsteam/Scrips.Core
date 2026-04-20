# Scrips.Core — Overview

**Audience:** Clinical leads, product managers, compliance owners. No code assumed.
**Last verified:** 2026-04-17 against commit `cc112c6`.

## What Scrips.Core is

Scrips.Core is the **shared foundation library** that every Scrips backend microservice imports. It is not itself an application — nothing in this repo is deployed and nothing in it answers an HTTP request on its own. Instead, it is the common vocabulary and rulebook that services like Patient, Scheduling, Billing, Provider, Practice, and Identity all agree to speak. `[CONFIRMED — README.md:14-24; Scrips.Core.All.sln]`

Concretely it ships five things:

1. **Data contracts (DTOs).** The exact shape of a patient, an appointment, an invoice, a provider, an organization, etc. — so that when the Scheduling service tells the Billing service "this appointment happened", both sides interpret the same fields the same way. `[CONFIRMED — Scrips.Core/Models/*]`
2. **Service client interfaces.** 11 Refit HTTP clients (one per internal service) and 10 gRPC proto definitions, so services call each other through named, type-checked contracts rather than loose URL strings. `[CONFIRMED — Scrips.Core/HttpApiClients/, Scrips.Core/Protos/]`
3. **Base database context classes** (`AuditableBaseDbContext`, `AuditableMultiTenantBaseDbContext`) that every service inherits from. These classes automatically detect entity changes and publish an audit event on every `SaveChanges()`. `[CONFIRMED — Scrips.BaseDbContext/AuditableBaseDbContext.cs:23-93]`
4. **A multi-tenant isolation mechanism.** The multi-tenant DB context extends Finbuckle's `MultiTenantDbContext`, which is how every service enforces "Clinic A cannot see Clinic B's data". `[CONFIRMED — Scrips.BaseDbContext/AuditableMultiTenantBaseDbContext.cs:11]`
5. **A shared authorization vocabulary** — JWT claim names (`tenant`, `orgId`, `orgRoles`, `sub`, `permission`), a permission naming scheme (`Permissions.{Resource}.{Action}`), and helper methods to pull them off an authenticated user. `[CONFIRMED — Scrips.Core/Shared/Authorization/ScripsClaims.cs, ScripsPermissions.cs, ClaimsPrincipalExtensions.cs]`

## Why the platform has it

Without Scrips.Core, each of the 11 microservices would define its own patient shape, its own appointment shape, its own claim names, its own audit format, and its own tenant-isolation code. That fragmentation is exactly what Scrips.Core was built to prevent — one source of truth for cross-service data, one audit pipeline, one tenant model. `[INFERRED — from the README's stated purpose (README.md:14-24) and from the fact that the 11 HttpApiClients and 10 protos are consumed from this single library]`

## Who depends on it

Eleven internal services are referenced by name in the HTTP client interfaces: Patient, Billing, Scheduling, Provider, Practice, Organization, Person, Identity, Master (lookups / AI search), Email Sender, and Notifications. `[CONFIRMED — Scrips.Core/HttpApiClients/*.cs]`. Nine of those also have matching gRPC proto contracts in `Scrips.Core/Protos/`. `[CONFIRMED]`

## What breaks if Scrips.Core disappears

Evidence-based, not speculation:

- **Audit trail stops.** The audit pipeline lives in `Scrips.BaseDbContext/AuditableBaseDbContext.cs` and its multi-tenant sibling. Services that inherit from these classes lose their automatic `SaveAudit` publish on every DB write. `[CONFIRMED — AuditableBaseDbContext.cs:66-93]` NABIDH compliance depends on that trail (see `compliance-notes.md`). `[INFERRED — inline code comment at AuditableBaseDbContext.cs:42-46 explicitly cites NABIDH]`
- **Tenant isolation breaks.** `AuditableMultiTenantBaseDbContext` is the class that extends Finbuckle's `MultiTenantDbContext`. Remove it and services fall back to non-tenanted DB contexts. `[CONFIRMED — AuditableMultiTenantBaseDbContext.cs:11]`
- **Cross-service calls lose their contracts.** All 11 Refit HTTP clients and 10 gRPC protos live here. Services would have to redefine them. `[CONFIRMED]`
- **JWT claim parsing fragments.** `ScripsClaims` and `ClaimsPrincipalExtensions` are the only definitions of the `tenant`, `orgId`, and `orgRoles` claim names. Services would disagree on what a token means. `[CONFIRMED — Scrips.Core/Shared/Authorization/ScripsClaims.cs]`

## User journeys

**Not applicable.** Scrips.Core is a shared library — it has no end-user flows. End-user journeys live in the consuming product services (Patient Portal, Admin, Scheduling UI). `[CONFIRMED — no controllers, no endpoints, no UI in this repo beyond `Scrips.WebApi/BaseApiController.cs` which is itself a base class for consumers]`

## Related product docs

- `business-rules.md` — the invariants Scrips.Core forces on its consumers
- `compliance-notes.md` — what NABIDH / Malaffi / HIPAA claims the code can back up
