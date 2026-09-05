# Clinix — Hospital Management System

A .NET 9 hospital management system covering patient registration, appointment scheduling, clinical follow-ups, and pharmacy inventory — built on a clean-architecture split with a transactional outbox driving asynchronous notifications.

Originally written during an internship, then hardened: the work since has focused on the things that decide whether a scheduling system is trustworthy — correctness under concurrency, reliable message delivery, and authorization that holds at the service boundary rather than in the UI.

---

## What is interesting here

**One provider, one slot — proven, not asserted.** Booking is a check-then-insert, which is a textbook race. Under load the original code let 19 of 30 concurrent overlapping bookings through: 18 double-bookings on a single doctor. It now holds at exactly one, verified by a test that spins up a real SQL Server database and fires 30–50 genuinely concurrent requests through separate DI scopes. See [Concurrency](#concurrency-how-double-booking-is-prevented).

**A transactional outbox that is actually transactional.** The appointment row and the notification event it raises are written in one transaction, so a crash can never leave a booking with no notification. The relay claims work with a leased, atomic `UPDATE … OUTPUT`, so multiple worker instances never deliver the same message twice.

**Failures are visible.** Messages that exhaust their retries are dead-lettered with the error that killed them, instead of being quietly marked as processed.

---

## Architecture

```
┌─────────────────┐
│  Clinix.Web     │  Blazor Server UI, auth, DI composition root
│  (Razor)        │  Hosts the background workers
└────────┬────────┘
         │
┌────────▼────────┐
│ Clinix.         │  Use cases, DTOs, validators, IUnitOfWork
│ Application     │  Transaction boundaries live here
└────────┬────────┘
         │
┌────────▼────────┐      ┌──────────────────────┐
│ Clinix.Domain   │      │ Clinix.Infrastructure│
│ Entities,       │◄─────┤ EF Core, repositories│
│ value objects,  │      │ SMTP/Twilio senders  │
│ domain events   │      │ Outbox relay worker  │
└─────────────────┘      └──────────┬───────────┘
                                    │
                              ┌─────▼─────┐
                              │ SQL Server│
                              └───────────┘
```

`Domain` references nothing. `Application` depends only on `Domain`. `Infrastructure` implements the interfaces `Application` declares. `Web` composes them.

### How a booking flows

```
Patient books
     │
     ▼
AppointmentAppService.ScheduleAsync
     │  opens a Serializable transaction
     ▼
Range-locked conflict read  ── conflict? ──► SlotUnavailableException
     │  no conflict
     ▼
INSERT appointment ──► flush to get identity
     │
     ▼
appointment.RaiseScheduledEvent()
     │
     ▼
COMMIT ── interceptor writes the OutboxMessage in the SAME transaction
     │
     ▼
OutboxProcessorWorker (every 10s)
     │  leases a batch atomically
     ▼
NotificationHandlers ──► SMTP / Twilio
     │
     ├── success ──► mark processed
     └── failure ──► backoff, retry, then dead-letter with the error
```

---

## Concurrency: how double-booking is prevented

Three layers, each doing a different job.

| Layer | Mechanism | Catches |
|---|---|---|
| Transaction | `IsolationLevel.Serializable` — SQL Server takes key-range locks over the scanned range | Partial overlaps |
| Statement | `WITH (UPDLOCK, HOLDLOCK)` on the conflict read | Partial overlaps, even if a future caller weakens the isolation level |
| Storage | `UX_Appointments_Provider_Start_Active` — unique filtered index on `(ProviderId, Start)` for slot-blocking statuses | Identical start times, for **any** writer, including ones that bypass the service |

The first two are redundant with each other by design, and that redundancy is deliberate: the isolation level is a property of the caller, and callers change. The index is the only guarantee that survives someone writing to the table directly.

The index is filtered to the statuses that actually occupy a slot (`Pending`, `Confirmed`, `Scheduled`, `Rescheduled`), so cancelling an appointment frees its slot for rebooking — a case the tests cover explicitly.

**What this does not do.** The index catches identical start times, not partial overlaps — SQL Server has no equivalent of a PostgreSQL `EXCLUDE USING gist` constraint over a range type. Full overlap exclusion at the storage layer is a reason to move to PostgreSQL, and it is on the roadmap below. Until then the application-level range lock is the primary guarantee, which is why it is tested rather than assumed.

### The test that proves it

[`DoubleBookingTests`](tests/Clinix.Tests.Integration/Scheduling/DoubleBookingTests.cs) runs against a throwaway LocalDB database with every migration applied. Each concurrent attempt gets its own DI scope — its own `DbContext`, its own transaction — so it has the same isolation two real HTTP requests would.

The discriminating case is `Only_one_of_many_concurrent_overlapping_bookings_succeeds`: 30 bookings, each two hours long, each starting one minute after the last. Every start time differs, so the unique index cannot reject any of them. Only the range lock stands between that and 30 overlapping appointments on one doctor.

Removing both the isolation level and the lock hint makes it fail exactly as expected:

```
Expected results.Count(r => r.Succeeded) to be 1 because overlapping windows
must serialise even though every start time differs, but found 19.
```

---

## Reliability: the outbox

Domain events are captured into `OutboxMessages` by an EF `SaveChanges` interceptor, inside the caller's transaction. The business write and the event are atomic — there is no window where one exists without the other.

`OutboxProcessorWorker` then relays them:

- **Claiming.** A single `UPDATE TOP (n) … OUTPUT INSERTED.*` with `ROWLOCK, READPAST, UPDLOCK` stamps a two-minute lease on a batch. Because it is one statement, two workers cannot claim overlapping sets, and `READPAST` means a busy row is skipped rather than blocked on. The relay scales horizontally.
- **Crash recovery.** A worker that dies mid-send loses its lease when it expires, and the message returns to the pool. That makes delivery **at-least-once** — handlers must be idempotent, and that is a property to design for, not a bug to fix.
- **Backoff.** Failures retry with exponential backoff plus jitter (`15s × 2^n`, capped at an hour), so a downstream outage does not produce a thundering herd on recovery.
- **Dead-lettering.** After five attempts a message is stamped with `DeadLetteredAtUtc` and `LastError` rather than marked processed. Nothing is lost silently.
- **Per-message commit.** A failure late in a batch cannot cause already-delivered messages to be re-sent on the next tick.

Both workers run as `IHostedService`, so they receive a real shutdown signal and can finish in-flight work instead of being torn down mid-send.

---

## Security

- **Fail-closed authorization.** `Components/Pages/_Imports.razor` applies `[Authorize]` to every routable page; public pages opt out explicitly with `[AllowAnonymous]`. A page that simply forgets an attribute is no longer reachable by anyone.
- **No secrets in the repository.** All credentials come from User Secrets locally and environment variables in deployment. See [`appsettings.Example.json`](Clinix.Web/appsettings.Example.json). CI runs Gitleaks on every push.
- **PII stays out of logs.** [`Pii`](Clinix.Application/Common/Pii.cs) masks emails and phone numbers and reduces message bodies to a length before anything reaches a log sink. Logs outlive the intentions of whoever wrote them.
- **Hardened cookies and headers.** Auth cookies are `Secure` + `HttpOnly` + `SameSite=Strict`; responses carry `X-Content-Type-Options`, `X-Frame-Options`, `Referrer-Policy`, and `Permissions-Policy`.
- **Login rate limiting.** A fixed-window limiter blunts credential stuffing against the phone-number login.
- **Zero known-vulnerable dependencies.** `NuGetAudit` runs in `all` mode, so transitive CVEs fail the build rather than hiding behind a direct reference.

---

## Getting started

**Requirements:** .NET 9 SDK and SQL Server LocalDB (ships with Visual Studio; also available standalone).

```bash
git clone <your-fork-url>
cd Clinix
dotnet restore
```

Seeding refuses to run without configured passwords — it will not fall back to well-known defaults:

```bash
cd Clinix.Web
dotnet user-secrets set "SeedAdmin:Password" "<a-strong-password>"
dotnet user-secrets set "Seeding:DefaultUserPassword" "<another-strong-password>"
cd ..
```

Apply migrations and run:

```bash
dotnet ef database update --project Clinix.Infrastructure --startup-project Clinix.Web
```

```bash
dotnet run --project Clinix.Web
```

Sign in with `admin@clinix.local` and the admin password you set. Demo doctors, patients, and staff are seeded with `Seeding:DefaultUserPassword`; they log in by phone number (see [`DataSeeder.cs`](Clinix.Infrastructure/Data/DataSeeder.cs)).

Notifications are disabled by default. To enable them, set `Notifications:Enabled` plus SMTP and/or Twilio credentials — the keys are listed in `appsettings.Example.json`.

### Tests

```bash
dotnet test
```

Unit tests need nothing. Integration tests need LocalDB — each run creates a uniquely named database, migrates it, and drops it afterwards. Without LocalDB they skip rather than fail.

```bash
dotnet test --filter "FullyQualifiedName~DoubleBookingTests"
```

---

## Project layout

| Project | Contains |
|---|---|
| `Clinix.Domain` | Entities, value objects (`DateRange`), domain events, `Result`. No dependencies. |
| `Clinix.Application` | Use-case services, DTOs, FluentValidation validators, repository and `IUnitOfWork` interfaces, PII masking. |
| `Clinix.Infrastructure` | EF Core `DbContext` and migrations, repositories, outbox relay, reminder worker, SMTP/Twilio senders. |
| `Clinix.Web` | Blazor Server components, authentication, DI composition. |
| `tests/Clinix.Tests.Unit` | Domain invariants — appointment and follow-up state machines, `DateRange` boundaries. |
| `tests/Clinix.Tests.Integration` | EF model validation and the concurrency suite against a real database. |

---

## Engineering decisions

**Why the Unit of Work owns every commit.** Repositories previously called `SaveChanges` themselves, which meant the transaction boundary depended on which repository you happened to touch — and made it impossible for a business write and its outbox row to share a transaction. Repositories now only stage changes; `IUnitOfWork` is the single commit point.

**Why `ExecuteInTransactionAsync` exists.** With `EnableRetryOnFailure` on, EF Core refuses user-initiated transactions unless the whole unit is replayable. Wrapping the transaction inside the execution strategy makes a retry re-run the entire unit — including the conflict check — rather than resuming half-applied.

**Why the conflict read uses raw ADO.NET.** A lock hint has no LINQ equivalent, and EF's result buffering under a retrying execution strategy does not cooperate with `FromSqlRaw` here. Issuing the command on EF's own connection and transaction keeps the lock semantics exact and obvious.

**Why at-least-once and not exactly-once.** Exactly-once delivery across a database and an SMTP server is not achievable without distributed transactions nobody wants. At-least-once with idempotent handlers is the honest design; the leasing and dead-lettering exist to make its failure modes visible.

**Why `AsyncLocal` and not `[ThreadStatic]`.** The domain-event interceptor guards against re-entrancy. An async `SaveChanges` can resume on a different thread-pool thread, so a `[ThreadStatic]` flag can leak or fail to apply. `AsyncLocal` follows the logical call, which is what the guard actually means.

---

## Known limitations and what is next

Honest list. These are known, not overlooked.

- **Partial-overlap exclusion is application-level only.** Moving to PostgreSQL would allow `EXCLUDE USING gist (provider_id WITH =, tstzrange(start_at, end_at) WITH &&)` and make overlapping appointments impossible at the storage layer.
- **Workers are hosted in the web process.** They should be a separately deployable worker service, so notification throughput scales independently of UI traffic.
- **The outbox is polled, not pushed.** A broker (RabbitMQ) would cut the up-to-10-second notification latency and remove steady-state polling.
- **No distributed lock on the reminder scan.** Multiple replicas would each scan for due follow-ups. A Redis lease or a shard key is needed before running more than one instance.
- **Notification handlers are not yet idempotent.** Delivery is at-least-once, so a `ProcessedMessages` table keyed by message id and handler is required to make redelivery safe.
- **Authorization still lives partly in components.** Route-level `[Authorize]` and per-page ownership checks are in place, but the rules should move behind the application services so a future REST API inherits them.
- **Roles are a string column.** A real `Role`/`Permission`/`UserRole` model with resource-based handlers is needed for anything beyond the current five fixed roles.
- **No audit trail.** A healthcare system needs an immutable record of who read or changed which patient record.
- **No containerization or observability.** Docker Compose, structured logging with correlation IDs, health checks, and OpenTelemetry tracing across the outbox boundary are the next infrastructure step.
- **Runtime target.** The solution targets `net9.0`; `Directory.Build.props` sets `RollForward=Major` so it runs on a newer installed runtime. Aligning the target framework with the deployed runtime is cleaner.
