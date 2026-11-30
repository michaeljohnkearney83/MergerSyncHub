# Role briefing: the parts of the job spec the project doesn't show in code

Short briefings on what the role asks for beyond the project: law-firm finance, Intapp, SOAP, .NET Framework,
Angular, workflow, user stories and Azure DevOps. Each section covers what it is, the words to use, how it connects
to what you've built, and the questions you're likely to get, with short answers.

Be honest in the room: you know these from study and from building the equivalent in this project, not from running
them in production. "I haven't used Intapp, but here's how I'd expect to integrate with it, and here's the same
problem in my project" is a strong answer.

- [Law-firm finance and billing](#law-firm-finance-and-billing)
- [Intapp](#intapp)
- [SOAP web services](#soap-web-services)
- [.NET Framework and .NET (Core)](#net-framework-and-net-core)
- [Angular for a React developer](#angular-for-a-react-developer)
- [Workflow and BPM](#workflow-and-bpm)
- [From user story to tasks](#from-user-story-to-tasks)
- [Azure DevOps](#azure-devops)

---

## Law-firm finance and billing

The spec asks for "Finance / Billing systems". In a law firm, money follows the **matter**, from the lawyer's time to
the client's payment.

**The lifecycle:**
1. **Time recording.** A **timekeeper** (fee earner) records time against a matter, usually in **6-minute units**
   (0.1 of an hour), with a narrative ("Drafting share purchase agreement"). Each entry is valued at a **rate**:
   standard, or one agreed with the client.
2. **Disbursements.** Costs paid on the client's behalf (court fees, counsel, experts, travel) are recorded against the matter too.
3. **WIP (work in progress).** Time and disbursements recorded but not yet billed.
4. **Pre-bill (proforma).** A draft bill the responsible partner reviews. They may **write down** time (not charge it all).
5. **Bill (invoice).** Fees + disbursements + tax (VAT in the UK). It becomes a **debtor** (accounts receivable).
6. **Collection.** The client pays, perhaps in part. Unpaid bills are chased; some are **written off**.

**The measures partners and finance watch:**

| Term | Meaning |
|---|---|
| **Realisation** | How much of the work's standard value turns into money: billed ÷ standard value (billing realisation), and collected ÷ billed (collection realisation). |
| **Lockup** | How long money is tied up: WIP days + debtor days. Lower is better; finance teams chase it hard. |
| **Utilisation** | Recorded hours against a target. |
| **Client account** | Money held for clients (for example a completion fund). In England and Wales it's governed by the **SRA Accounts Rules** and kept strictly separate from the firm's own money. |

**The systems:** **Elite 3E** and **Aderant** (Expert, and the cloud Aderant One) are the main legal finance and
practice management systems. Large firms also use time-capture tools (such as Intapp Time) that post entries into them.

**E-billing:** big corporate clients, especially in the US, require bills as **LEDES** files (the Legal Electronic Data
Exchange Standard: LEDES 1998B is a pipe-delimited text file; there's an XML version too), with each line coded using
**UTBMS** task and activity codes. The client's e-billing platform checks them against the **outside counsel guidelines**
and can reject lines. That's an integration and data-quality problem, very like the billing feed.

**How it connects to your project:** the billing feed loads bills (fees, disbursements, tax, amount paid, status) per
matter, checks totals to the penny, and holds money as `decimal(19,2)`. A natural next step is a report of
billed against outstanding per matter or client, and lockup by practice area.

**Likely questions:**
- *"Why would finance data need integrating?"* Partners want one view of a client: matters, billed, outstanding.
  After a merger, the two firms' finance systems also have to be reconciled before they're combined.
- *"What could go wrong in a billing integration?"* Totals that don't add up, currency, double loading a file, bills
  for matters that don't exist yet, and timing (a payment posted after the export ran). Each has a check in the feed.

---

## Intapp

The spec lists "Development of systems using Intapp suite of products". **Intapp** makes cloud software for
professional services firms, and most large law firms use some of it. The products you're most likely to hear about:

| Product | What it does | Why it needs integrating |
|---|---|---|
| **Intapp Intake** (and the older **Intapp Open** platform) | New business intake: a form-driven **workflow** to take on a new client or matter, with approvals | It feeds the new matter into the practice management system once approved |
| **Intapp Conflicts** | Searches existing clients, matters and parties for conflicts of interest | It needs a clean, current copy of every client and party: exactly the combined register this project builds |
| **Intapp Walls** | Ethical walls (information barriers): blocks people from documents and data on matters they mustn't see | Enforces access in other systems: the document management system (iManage, NetDocuments), SharePoint, finance |
| **Intapp Time** | Helps lawyers capture time, including suggesting entries from their activity | Posts time entries into the finance system |
| **Intapp Terms** | Tracks client engagement terms and outside counsel guidelines | Billing and time recording must follow them |
| **Intapp DealCloud** | Relationship and deal management (CRM) | Needs client and matter data from the core systems |

**Integration in practice:** Intapp products exchange data with the practice management and finance systems through
Intapp's own integration tooling and APIs, typically on a schedule, plus workflow steps that call out to other systems
(for example, opening the matter in Elite or Aderant once intake is approved). The questions are the same as in your
project: which system is the source of truth for each field, how often to sync, what happens to a record that fails,
and who fixes it.

**How it connects to your project:**
- **Duplicate clients across both firms** is the conflicts problem. After a merger, a conflicts search has to treat
  "ACME Holdings Ltd" (Firm A) and "ACME Holdings Corp" (Firm B) as the same party, or it misses a conflict. A data
  steward confirming duplicates is what keeps conflicts searches right.
- **Row-level security and role-based access** are the same idea as ethical walls: restricting who sees which client's data.
- **Intake is workflow/BPM** (see below), which the spec also lists.

**Likely questions:**
- *"Have you used Intapp?"* "Not directly. I understand it as intake and conflicts workflow, ethical walls and
  time capture, all of which depend on clean client and matter data. That's the problem my project solves: one
  de-duplicated register that a conflicts search could rely on."
- *"How would you approach an Intapp integration?"* Find out which system owns each field, use Intapp's supported
  integration route rather than writing to its database, make the sync idempotent, and give support a way to see and
  replay failures.

---

## SOAP web services

The spec asks for "REST APIs / SOAP / SFTP". Many finance, HR and older legal systems still expose **SOAP**.

| | REST (your Firm B API) | SOAP |
|---|---|---|
| Message | JSON (usually), shaped as each API likes | XML inside a standard **envelope** (`<soap:Envelope><soap:Body>...`) |
| Contract | Often OpenAPI (Swagger), sometimes none | **WSDL**: a machine-readable description of every operation and type |
| Transport | HTTP verbs: GET, POST, PUT, DELETE | Almost always HTTP POST to one endpoint; the operation is named in the body or the `SOAPAction` header |
| Errors | HTTP status codes (404, 503...) | A **SOAP fault** in the body (often with HTTP 500) |
| Security | Usually OAuth tokens, API keys | Can also use **WS-Security** (signed or encrypted messages, username tokens in the header) |

**In .NET:**
- **Calling SOAP:** generate a typed client from the WSDL (Visual Studio's *Add Service Reference*, or the
  `dotnet-svcutil` tool). Modern .NET has the WCF *client* packages (`System.ServiceModel.*`), so calling SOAP works fine.
- **Hosting SOAP:** classic WCF services only run on .NET Framework. On modern .NET, **CoreWCF** is the supported route.
- **Test** with SoapUI or Postman, and log the raw request and response when diagnosing a fault.

**Why legacy systems still use it:** the WSDL is a strict contract, and the tooling generates the client, so it suits
enterprise systems that change slowly. It's verbose, though, and harder to call from a browser.

**How it connects to your project:** SOAP is XML with a contract, like the billing export. You validate the bill file
against an XSD, and a WSDL contains XSD types for its messages. The same principles apply: a typed client, a contract
check, faults treated like failed records, and the same retry and circuit-breaker rules as Firm B's REST API.

**Likely questions:**
- *"How would you call a SOAP service from .NET?"* Generate a client from the WSDL, configure the binding (endpoint,
  security, timeouts), wrap calls with retries for transient faults only, and log the fault detail.
- *"SOAP or REST for a new API?"* REST and JSON for new work, unless the consumers or the standards require SOAP.

---

## .NET Framework and .NET (Core)

The spec says "C# / .NET Framework" and ".NET Framework & .NET Core": expect a mix of old and new code.

| | .NET Framework (4.8.x) | .NET (formerly .NET Core, now .NET 8, 9, 10...) |
|---|---|---|
| Runs on | Windows only | Windows, Linux, macOS, containers |
| Status | Maintained (security fixes, ships with Windows), no new features | New version every November; even numbers are **LTS** (3 years): .NET 8, .NET 10 |
| Web | ASP.NET: Web Forms, MVC 5, Web API 2, built on `System.Web`, hosted in **IIS** | ASP.NET Core: a middleware pipeline, the **Kestrel** server (behind IIS or a proxy, or alone), minimal APIs and MVC |
| Configuration | `web.config` / `app.config` (XML), `ConfigurationManager` | `appsettings.json`, environment variables, user secrets, Key Vault, through the options pattern |
| Dependency injection | Added by a third-party container (Autofac, Unity...) | Built in |
| Data | Entity Framework 6, ADO.NET, Dapper | EF Core, ADO.NET, Dapper |
| Services | WCF (SOAP), Windows Services | gRPC, minimal APIs, CoreWCF; **Worker Services** (like your SyncHub.Worker) |
| Projects | Old-style `.csproj`, `packages.config` | SDK-style `.csproj`, `PackageReference` |

**Migrating:** start with libraries (target **.NET Standard 2.0** so both can use them), then move services one at a
time. For a big web app, migrate **incrementally**: a proxy (YARP) sends migrated routes to the new ASP.NET Core app and
the rest to the old one until nothing is left (the "strangler fig" pattern). Microsoft's upgrade tooling helps with
project files and packages, but the work is in the APIs that don't exist any more (`System.Web`, AppDomains, Remoting,
WCF hosting).

**How it connects to your project:** everything you built is modern .NET 10: the options pattern, built-in DI,
`BackgroundService`, minimal APIs, `IHttpClientFactory` with resilience. That's what you'd move legacy code
*towards*, so you can explain both ends.

**Likely questions:**
- *"What's the difference between .NET Framework and .NET Core?"* The table above: Windows-only and maintained versus
  cross-platform and actively developed, plus the web stack and configuration differences.
- *"How would you approach maintaining a .NET Framework app?"* Respect what's there (`web.config` transforms, IIS
  settings), keep changes small, add tests around what you touch, and move shared logic into .NET Standard libraries
  so a later migration is easier.

---

## Angular for a React developer

The spec says "Angular / React". You know React; Angular solves the same problems with a full framework.

| React (your dashboard) | Angular |
|---|---|
| A library: you choose the router, state, HTTP client | A full framework from Google: router, HTTP client, forms, testing and DI included |
| Function components and JSX | Components: a TypeScript class with a `@Component` decorator and an HTML template |
| Props | `@Input()` properties (or `input()` signals in newer versions) |
| Callback props | `@Output()` with an `EventEmitter` (or `output()`) |
| `useState` | Component fields, or **signals** in newer versions |
| `useEffect` on mount | Lifecycle hooks such as `ngOnInit` |
| `api.ts` (a typed `fetch` wrapper) | An `@Injectable` **service** using `HttpClient`, injected into components (DI, like ASP.NET Core) |
| `usePolling` | **RxJS**: `interval(30000).pipe(switchMap(() => this.api.getRuns()))` |
| `{cond && <X/>}`, `.map()` | Template control flow: `@if`, `@for` (older code: `*ngIf`, `*ngFor`) |
| Vite | The Angular CLI (`ng new`, `ng generate component`, `ng serve`) |

The big ideas to name: **TypeScript everywhere**, **dependency injection** (services injected into components),
and **RxJS observables** for async work (HTTP calls return observables, not promises).

**Likely question:** *"You've used React. Could you work in Angular?"* "Yes. The concepts carry over: components,
inputs and outputs, a typed API service, reactive state. Angular is more opinionated, with DI and RxJS built in, and
its DI model is the same idea as ASP.NET Core's, which I use already."

---

## Workflow and BPM

The spec mentions "workflow/BPM". **BPM** (business process management) means modelling a business process as
steps, decisions and people, then running it in software that tracks every case through it.

**The building blocks:**
- **States and transitions:** a case moves New → Under review → Approved → Done.
- **Human tasks:** steps a person must complete (approve, review), often with a deadline (**SLA**) and escalation.
- **Automated steps:** call a system (open the matter in the PMS, send an email).
- **Rules:** which path to take, such as "risk review needed if the client is in a sanctioned country".
- **Audit:** who did what, and when.

The standard notation is **BPMN** (flowchart-like diagrams of the process).

**In a law firm:** new business intake (conflicts check, then risk and partner approval, then matter opening), matter
closure, file transfers, joiners and leavers, invoice approval. Tools range from Intapp Intake/Open to **Power Automate**,
**Azure Logic Apps**, and .NET workflow libraries such as Elsa.

**How it connects to your project:** you've built small workflows already.
- The **dead-letter lifecycle** is a state machine: New → ReplayRequested → Resolved or Ignored, with who and when recorded.
- **Duplicate review** is a human task: a data steward confirms or rejects each pair; nothing happens automatically.
- **Joiner/mover/leaver** in the directory admin centre is a process with a one-time password and a forced change.

**Likely question:** *"How would you automate a manual process?"* Map it with the people who do it first (the
steps, decisions, exceptions and who approves), measure where the time goes, automate the repetitive system steps,
keep humans for judgement, and record every step so it can be audited.

---

## From user story to tasks

The spec: "breaking down user stories into technical implementation tasks... keeping in mind the UX of the final product".
Use the billing feed as your worked example, because you can describe it in detail.

**The story:**
> *As a finance analyst, I want bills from the finance system to appear in the hub against their matters,
> so that I can report what's billed and outstanding per client without exporting spreadsheets.*

**Acceptance criteria** (testable, written with the user):
- A nightly export loads by 7am; if it hasn't, support is alerted.
- A bill appears against the right matter, with its fees, disbursements, tax, total and amount paid.
- A file that's incomplete or corrupt doesn't load at all, and finance is told why.
- A bill that fails a check is shown to support with a plain-English reason and can be corrected and reloaded.
- The same file never loads twice.

**Technical tasks:**
1. Agree the file contract with finance (fields, format, control totals, naming, delivery time): the XSD.
2. Set up SFTP access: an account, key-based sign-in, the host key, firewall rules.
3. Database: staging and core tables, the merge procedure, the file ledger.
4. Reader: schema validation, control totals, XXE-safe parsing.
5. Business rules (the mapper), with unit tests for each rule.
6. Feed service: download, ledger check, load, archive or reject, run records.
7. Replay support and the self-healing re-queue for orphan bills.
8. Monitoring: metrics and the missing-file and rejected-file alerts.
9. Integration tests against real SFTP and SQL Server containers.
10. Docs, the support runbook, and a demo script.

**Where UX comes in:** error messages written for the analyst who reads them ("fees 1,000 + disbursements 50 +
tax 210 = 1,260, but the total is 1,270", not "validation failed"); the exception shown on the existing dashboard
rather than a new tool; a rejected file explained in one line that support can forward to finance.

**Likely question:** *"How do you estimate?"* Break it down as above, estimate the tasks, flag the unknowns (here,
SFTP access and agreeing the contract with another team, which usually take longest), and deliver a thin slice first:
one file, happy path, end to end.

---

## Azure DevOps

The spec: "DevOps practices using Azure DevOps for managing code and deployments". Your project uses GitHub Actions;
the ideas are the same, but the names differ.

| Azure DevOps | What it is | GitHub equivalent |
|---|---|---|
| **Boards** | Work items (epics, features, user stories, tasks, bugs), backlogs, sprints | Issues and Projects |
| **Repos** | Git repositories; **branch policies**: required reviewers, linked work items, a passing build before merge | Repositories, branch protection |
| **Pipelines** | YAML pipelines (`azure-pipelines.yml`): stages → jobs → steps, run on **agents** | Actions workflows, runners |
| **Agents** | Microsoft-hosted, or **self-hosted** inside the firm's network when a pipeline needs on-premises access (a SQL Server or SFTP host) | Self-hosted runners |
| **Service connections** | How a pipeline signs in to Azure; best with **workload identity federation** (no stored secret) | OIDC federation |
| **Environments** | Deployment targets with **approvals and checks** before a stage runs | Environments with required reviewers |
| **Variable groups** | Shared settings, which can be linked to **Key Vault** | Secrets and variables |
| **Artifacts** | Private NuGet and npm feeds | GitHub Packages |
| **Test Plans** | Manual test case management | (no direct equivalent) |

**What a pipeline for this project would look like:** a **build stage** (restore, build with warnings as errors, unit
tests, integration tests, publish the container images and test results); then **deploy stages** for test and production,
each an environment, with production needing an approval. Older Azure DevOps setups use *classic release pipelines*
(defined in the UI rather than YAML); YAML multi-stage pipelines are the current approach.

**Likely question:** *"Have you used Azure DevOps?"* "My project's CI is GitHub Actions: every push builds with
warnings as errors, runs 99 tests including integration tests against real SQL Server and SFTP containers, builds the
front ends and lints the infrastructure. In Azure DevOps that's a YAML pipeline with the same stages, branch policies
requiring a green build, and environments with approvals for deployment."
