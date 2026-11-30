# Using this project in the Winston Taylor interview

The project is built to give you a concrete, honest example for each thing the role asks for.
Present it as **a personal project to explore the merger's integration problem**, not commercial work.
Use it alongside your real work examples, not instead of them.

For the parts of the job spec the project doesn't show in code (law-firm finance and billing, Intapp, SOAP, .NET
Framework, Angular, workflow/BPM, user stories, Azure DevOps), see the **[role briefing](role-briefing.md)**.

Opening line, if asked what you've been doing to prepare:
> "I wanted to understand the integration side of the merger properly, so I built a small model of it:
> two practice management systems, one legacy SQL Server and one REST API, feeding a combined client
> and matter register, with SSRS and Power BI on top and a support dashboard for third-line work."

### The one-minute version

Practise this out loud until it takes about 60 seconds. Four beats: the problem, what it does, how it's run, where it goes next.

> "When two firms merge, each has its own practice management system, so the first problem is one trustworthy list of
> clients and matters. I modelled that: a legacy SQL Server for one firm and a flaky REST API for the other.
>
> A .NET worker syncs both incrementally, stages the data and merges it set-based, so reruns are safe. Bad records go to a
> dead-letter queue instead of stopping the batch, and a React dashboard lets support fix and replay them. Every count
> reconciles, so nothing goes missing silently.
>
> It's run like production: role-based sign-in, OpenTelemetry metrics and logs in Grafana, and CI on every push that
> runs the integration tests against a real SQL Server.
>
> And it's designed for Azure: Bicep templates for Container Apps, Entra-only Azure SQL and managed identities, so
> there are no passwords. I set up the Entra side by hand in my own tenant and pointed the API at it with two settings."

---

## Where each requirement shows up

| They're looking for | Point to | One-line version |
|---|---|---|
| C# / .NET Core, maintainable code | `SyncHub.Worker`, `SyncHub.Core` | Dependency injection, options, background service, pure rules library with unit tests |
| Integrations, APIs, data exchange | `Connectors.cs`, `SourceSyncService.cs` | Incremental watermark sync from both a database and a paged API |
| SFTP, XML, file-based ETL, finance/billing data | `BillingFeedService.cs`, `BillExport.xsd`, `08_billing.sql` | Nightly bill export over SFTP: schema and control totals reject a broken file whole, bad bills are dead-lettered, a hash ledger stops double loads |
| Reliability | `Program.cs` (resilience), merge procedures | Retries with backoff, circuit breaker, idempotent merge, dead letters, replay |
| SQL Server and T-SQL performance | `04_synchub_procedures.sql`, `database/perf` | Set-based MERGE, SqlBulkCopy, TVPs, covering index for the extract |
| Third-line support | Dashboard Exceptions tab, correlation ids | Find the failing record, see why, fix the data, replay, all audited |
| Data fixes and migrations | Payload edit and replay, Mappings tab | Data fixes without touching production tables by hand |
| SSRS / Power BI | `reports/` | Paginated exceptions report; Power BI project with star schema, DAX, row-level security, least-privilege reporting login |
| React | `dashboard/` | TypeScript, typed API client, polling, simple components |
| Security and access | `CorpDirectory.Api`, `directory-admin/`, Support API policies | Signed tokens, roles from groups, joiner/leaver process, lockout, audit |
| Azure infrastructure | `infra/` (Bicep), `docs/azure-architecture.md` | Container Apps, Entra-only Azure SQL, managed identities, Key Vault, budget; one resource group, `what-if` before anything is created |
| Identity (Entra ID) | `infra/entra-setup.ps1`, `docs/azure-lab.md` | App registrations, scopes, app roles, consent, assignment required; set up by hand and checked end to end with a real token |
| Testing and delivery | `.github/workflows/ci.yml`, `tests/` | Every push: build with warnings as errors, 69 tests (integration against real SQL Server in a container), front-end builds, infrastructure lint |
| Monitoring | `monitoring/`, `SyncHub.Observability` | OpenTelemetry once in code; Grafana locally, Application Insights in Azure, no code change |
| Law-firm awareness | Duplicate detection, RLS notes | Shared clients across both firms means conflicts; ethical walls |
| Challenging process | "Self-healing orphans", reconciliation | Removed a whole class of support tickets; proves the numbers |

---

## STAR answers built from the project

### "Tell us about an integration you designed." (for Paul)

- **Situation:** Two firms merge. Client and matter data sits in a legacy SQL database and a REST API, each with its own codes, time zones and data-quality problems.
- **Task:** Keep a combined register up to date without manual rekeying, and make failures visible and fixable.
- **Action:**
  - Incremental sync using watermarks, staging with SqlBulkCopy, and a set-based, idempotent MERGE.
  - The watermark only moves after the merge commits, so retries are always safe.
  - Bad records go to a dead-letter table with the raw payload. They're never silently dropped and never block the batch.
  - The API connector uses the standard .NET resilience handler: retries with backoff and jitter, timeouts and a circuit breaker.
- **Result:** The integration is designed to ride out the mock API's 10% simulated outage rate without failed runs, and every record is accounted for in a reconciliation (source = hub + exceptions + ignored). *Run it and check the dashboard before you quote any numbers. Use figures you've actually seen.*
- **Why it's built this way:** Idempotency makes retries safe. Dead letters keep one bad row from stopping 75,000 good ones. Staging plus MERGE is set-based, not row-by-row.

### "Describe a complex issue you investigated." (for Dawn)

Use a real work example first if you have one. This one works as a supporting story, or as a fallback:

- **Situation:** Matters were failing as orphans: their client wasn't in the hub.
- **Root cause:** The client record itself had failed validation (no name in the legacy system), so every one of its matters failed after it. It was a cascading failure, and the matter errors were only a symptom.
- **Action:** Fixed the client record through the dashboard and replayed it. Then changed the merge so orphan matters are linked to the client they're waiting for and re-queue themselves automatically when it arrives.
- **Result:** A whole category of repeat tickets disappeared. The lasting fix was also raised with the source system's owners, because a data fix in the hub only unblocks the integration.

### "How do you approach SQL performance?"

- Measure first: `SET STATISTICS IO, TIME ON` and the actual execution plan.
- The legacy extract did a clustered index scan of 75,000 rows on every incremental run. A covering index on `(LAST_MODIFIED, MATTER_ID)` turned it into a seek.
- Mention the trade-off: the extra index costs a little on every write. If it's a vendor database where you can't add indexes, the alternatives are Change Tracking or reading from a replica.
- **Linked servers** (`database/perf/linked_server_openquery.sql`): SQL Server only pushes a filter across the link if
  it can translate it. A local function in the WHERE clause made 75,436 rows cross instead of 7,675. `OPENQUERY`, or
  `EXEC ... AT` with real parameters for incremental copies, runs the query at the source. ODBC sources make this matter more.
- Other examples in the code:
  - Avoiding `@p IS NULL OR col >= @p` (it prevents seeks)
  - Set-based MERGE instead of loops
  - Chunked deletes in the purge job
  - Dapper's nvarchar parameters against varchar columns causing implicit conversions

### "How do you turn requirements into a solution and keep people informed?"

- The reconciliation table is the communication tool: one table that tells a non-technical stakeholder "everything is accounted for" or "here's exactly what's outstanding".
- Duplicate detection only suggests matches, and people decide. Explain why: a false merge of two clients is a conflicts risk, so the business keeps control.

---

### "How do you handle security and access?"

- Sign-in happens in a separate directory, a mock of Entra ID. It issues RS256-signed tokens; the Support API validates them using the directory's published keys and never sees a password.
- Access is given through **groups mapped to app roles**: Viewer, Support Analyst, Data Steward, Administrator. The API enforces each action, and the dashboard only shows what your role allows.
- Who made a change is taken from the token, so the audit trail can't be faked.
- Joiner, mover and leaver steps are built in:
  - new starters get a one-time password and must set their own at first sign-in;
  - moving teams means changing groups;
  - leavers are disabled, not deleted, so their history stays.
- Be honest about the limits. A disabled user's existing token lasts until it expires (60 minutes). In production you'd use Entra ID, MSAL and token revocation (continuous access evaluation).
- **Law-firm angle:** the same group-to-role pattern is how you'd implement ethical walls, with access restricted per client or matter.
- **Proven against real Entra:** the mock was built to Entra's shape (OIDC discovery, signed tokens, `roles` claim), so
  switching the API to Entra took two settings and no code. You did it yourself in Lab 3 and saw 200, 401, 403 and 409.

---

## Azure and identity

The role involves Azure infrastructure, so expect follow-ups here. Be honest about depth: you've designed the Azure
deployment and validated the templates, set Entra up for real, and (once Lab 4 is done) deployed and explored the
platform resources yourself. You haven't run Azure in production.

### The architecture in 30 seconds

> "Everything that's a container today becomes a Container App, so the images don't change, only configuration. The
> databases go to Azure SQL with Entra authentication only, so no SQL logins exist. Each app has a managed identity,
> which gets exactly three things: pull its image, read its secrets from Key Vault, and a contained database user with the
> rights it needs. Monitoring is Application Insights, because the code already speaks OpenTelemetry. It's all one resource
> group in UK South, in Bicep, with a budget alert, and `what-if` shows every change before it's made."

### Concepts to explain without notes

| Concept | Plain version |
|---|---|
| Tenant → management groups → subscriptions → resource groups → resources | Identity boundary → policy and governance grouping → billing and access boundary → lifecycle unit (delete together) → the thing itself |
| App registration vs enterprise application | The app's definition (the developer's, one per app) vs its instance in a tenant (the tenant admins'; assignments, consent and sign-in logs live there) |
| Scope vs app role | What a *client app* may do on a user's behalf (granted by consent, `scp` claim) vs what a *user* may do (granted by an admin, `roles` claim) |
| Assignment required | No role, no token: Entra refuses at sign-in (AADSTS50105) instead of handing out a token with no roles |
| Admin consent | One admin agrees for the whole tenant that an app may use the permissions it asks for, so users aren't prompted |
| Managed identity | An identity Azure creates and rotates for a resource; the app asks the platform for a token, so there's no secret to store |
| Key Vault with RBAC | Access by Azure roles (Key Vault Secrets User), the same model as everything else, instead of per-vault access policies |
| Declarative (Bicep) vs imperative (script) | Describe the end state and let Resource Manager work out changes (`what-if`, idempotent, fixes drift) vs a sequence of steps that has to check before each change |
| OIDC federation for deployments | GitHub Actions proves who it is with a short-lived token Entra trusts, so no deployment secret is stored in GitHub |

### Questions Paul might push on (Azure)

- **"Why Container Apps and not AKS or App Service?"**
  AKS is a cluster to run and patch, overkill for six small services. App Service would work for the APIs, but Container
  Apps runs the same images as Docker, scales to zero, and suits the always-on worker. I'd revisit at scale or if the
  firm already runs AKS.
- **"How do the apps get their secrets?"**
  Mostly they don't need any: managed identities for SQL and the registry. The two real secrets (Firm B's API key and the
  token signing key) are in Key Vault, referenced by the Container Apps through their identity.
- **"How would you connect to Firm A's on-premises database?"**
  Site-to-site VPN or ExpressRoute into a VNet, with the Container Apps environment inside it. The demo uses an Azure SQL copy instead.
- **"What changes for production at a law firm?"**
  Private endpoints with public access off, VNet integration, Front Door with WAF, zone-redundant SQL with a failover group,
  Azure Policy, Defender for Cloud, and alert action groups to the on-call rota. It's all in the *Demo vs production* table.
- **"How do you deploy safely?"**
  CI on every push already. Deployment would be a second workflow: OIDC sign-in, `what-if` posted for review, an approval
  gate (GitHub environment), then deploy, then smoke tests. Infrastructure and app changes go through the same review.
- **"How do you control cost?"**
  Scale to zero, serverless SQL on the free offer with auto-pause, a Log Analytics daily cap, a budget alert, and one
  resource group to delete. Estimate before deploying.
- **"Bicep or Terraform?"**
  Bicep for Azure resources: native, no state file, day-one support for new resource types. I kept Entra in a script because
  Bicep's Microsoft Graph extension has no `what-if` or deployment stacks. Terraform's `azuread` provider is the
  alternative if a team wants one tool and plan/destroy for everything. Ask which they use.
- **"Data residency?"**
  UK South for a UK firm's data; UK West as the paired region for disaster recovery.

---

## STAR answers from the Azure and identity work

These happened in your own tenant this week. Present them as personal-project experience, and say so.

### "Tell us about a time something looked done but wasn't."

- **Situation:** Setting up Entra by hand, the portal showed admin consent as granted for the dashboard app.
- **Task:** Confirm the setup actually worked, not just that the portal looked right.
- **Action:** My verification script reads the configuration back from Microsoft Graph, and it failed the consent check.
  I queried Graph directly: there was no consent grant at all. I granted it again through the admin-consent URL,
  signed in as the Global Administrator, and re-checked.
- **Result:** It passed 27 of 27 checks, including a real token with the right audience, issuer and role.
- **Lesson:** Check against the source of truth, not the UI. It's the same reason the sync has a reconciliation step.

### "Describe an access problem you diagnosed."

- **Situation:** My setup script could register apps and create groups, but admin consent failed with *Insufficient privileges*.
- **Task:** Find out why without guessing at permissions.
- **Action:**
  - Decoded the CLI's Graph token: it had the right permission scope, but the account's only directory role was *User*.
  - Found that the account named `admin@` had no admin roles; the tenant's Global Administrator was a different account.
  - Changed the script to warn and carry on, rather than stop, at the one step that needs an admin.
- **Result:** The rest of the setup completed, and consent became one documented admin step.
- **Least privilege:** I'd give the automation account Cloud Application Administrator (plus Reports Reader for logs),
  not Global Administrator.

### "Walk me through troubleshooting a 401."

From the Lab 3 exercise, where you broke it on purpose:
1. **No token, or an invalid one?** Check whether the client sent a token and got a fresh one.
2. **Read the API's log:** the `IDX` code names the failed check.
   - **IDX10214:** audience, so the token was for a different API.
   - **IDX10205:** issuer, so a v1 token or the wrong tenant.
   - **IDX10223:** the token has expired.
   - **IDX10503:** the signature, or keys that never loaded.
3. **Decode the token locally and compare** `aud`, `iss` and `exp` with the API's settings. Never paste a live token into a website.
4. **403 is a different problem:** the token is fine but the `roles` claim doesn't satisfy the endpoint's policy. Check the
   user's assignment, and remember a role change only applies at their next token.

### "How do you test infrastructure?"

- **Cheap layers first:**
  - **Lint:** Bicep lint and PSScriptAnalyzer in CI.
  - **Pre-flight:** `validate` and `what-if`. `validate` is how I found my own subscription was disabled.
- **Then verify the real thing:** the Entra script has a read-only `-Verify` mode, which checks every setting and gets a real token.
- **Expensive end-to-end tests last:** deploy to a throwaway resource group, smoke-test, delete.
- **Idempotency is a test:** run it twice, and the second run should change nothing.
- **Linter exceptions are documented, not hidden:** a plain-text sqlcmd password parameter is suppressed on that one
  parameter with a written justification, not by switching the rule off for every script.

---

## Third-line support quick-fire

Short answers to "what would you check?"

| Report | First checks |
|---|---|
| "I can't sign in" | Entra sign-in logs for that user: the AADSTS code says why. 50126: bad password. 50105: not assigned to a role. 65001: consent missing. 53003: blocked by Conditional Access. 700016: the app isn't in this tenant |
| "I can sign in but can't do X" | A 403. Compare the `roles` in their token with the endpoint's policy; check their assignment or group; a fresh sign-in picks up changes |
| "My role change isn't working" | Tokens carry roles from sign-in time (about an hour). Sign out and back in. The same applies to disabling a leaver |
| "The sync stopped overnight" | The time-since-success alert and run history; the last run's status and error; whether the source is reachable (circuit breaker open?); dead letters for a new error type |
| "Numbers don't match between systems" | The reconciliation: source = in hub + open exceptions + ignored. The difference is one of those buckets |
| "The app can't reach Azure SQL" (Azure) | The managed identity's database user exists (`CREATE USER … FROM EXTERNAL PROVIDER`); the connection string's client id matches the identity; the firewall or private endpoint; the database isn't auto-paused (serverless resumes on first connection, which takes a few seconds) |
| "The deployment failed" (Azure) | The deployment's operation details in the resource group; `what-if` to see what it tried; policy denials and quota are the usual causes |

## Questions Paul might push on, and good answers

- **"Why not just call the API directly from the database or use SSIS?"**
  SSIS would work for Firm A. The C# worker gives one place for both a database source and an API source, unit-testable rules, modern resilience, and logs that fit with the rest of the .NET estate. For large pure database-to-database moves, SSIS or Azure Data Factory is reasonable, and I'd say so.
- **"Would you use serverless for this?"**
  Partly. A queue-triggered function suits replays and webhooks. But the full load is long-running and needs on-premises SQL access, so a worker service (or a container) suits the main sync better. It depends on where the target architecture is going, which is a good thing to ask him.
- **"How would this scale?"**
  - Batches are already bounded.
  - Next steps: keyset paging, parallelising sources, incremental loads into reporting using `LastSyncRunId`, and partitioning staging.
  - The merge is set-based, so it scales well with volume.
- **"What about LLMs?"**
  - The combined register is the foundation any AI work needs: clean, de-duplicated, with clear ownership.
  - An obvious first use is suggesting practice-area mappings or explaining a duplicate match for the reviewer.
  - Keep a person approving the result, and keep client data within the firm's tenant.

## Questions to ask them

- Which systems are first in line for integration between the two firms?
- Is there a target integration pattern yet (an integration platform, events, direct APIs), or is that still being designed?
- How do support and development work split across the team, and across UK and US time zones?
- Where do SSRS and Power BI sit today, and is paginated reporting moving to the Power BI service?
- What would a great first six months look like in this role?
- **Azure:** How far along is the landing zone: subscriptions per environment, Azure Policy, a hub network? Do you
  write infrastructure as Bicep or Terraform, and does it deploy through pipelines?
- **Identity:** Will the two firms' tenants be merged, or kept separate with cross-tenant access for now? Which Entra
  licences do you have (P1/P2 for Conditional Access, group-based access, Privileged Identity Management)?
- **Operations:** What do you monitor with today (Azure Monitor, Application Insights, something else), and who's on call?

## Before the interview

- Run the demo end to end once (README's *A 10-minute demo*) and note real figures from the dashboard: run counts,
  exceptions, reconciliation. Quote only numbers you've seen.
- Say the one-minute pitch out loud three times.
- Open the GitHub repository and check the CI badge is green.
- Have the portal open, signed in, on Enterprise applications → SyncHub Support API, in case you're asked to show it.
- After Lab 4, update the Azure section's "honest about depth" line with what you deployed and saw.
