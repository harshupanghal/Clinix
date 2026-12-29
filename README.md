# Clinix — Hospital Management System

A .NET 10 hospital management system covering patient registration, appointment scheduling, the front desk, visit records and prescriptions, the pharmacy and its stock, and an audit log — built on a clean-architecture split with a transactional outbox driving asynchronous notifications.

Originally written during an internship, then hardened: the work since has focused on the things that decide whether a scheduling system is trustworthy — correctness under concurrency, reliable message delivery, and authorization that holds at the service boundary rather than in the UI.

---

## What each person does with it

| Who | What they can do |
|---|---|
| **Patient** | Find a doctor by symptom, book, move or cancel a visit, read and print the visit record and prescription afterwards. |
| **Receptionist** | See the day's appointments, check patients in, find or register a patient, and book, move or cancel on their behalf. |
| **Doctor** | See who has arrived, write the visit record and prescription next to the patient's allergies and earlier visits, set working hours and time off, plan follow-ups. |
| **Chemist** | Work through open prescriptions, hand out medicines in full or in part, and keep the stock. |
| **Administrator** | Manage accounts and calendars, and see who opened or changed which record. |

A few rules worth knowing:

- **A visit record locks 24 hours after the visit is completed.** After that the doctor can only add dated corrections below it. A patient sees the record once the visit is completed.
- **Handing out a medicine takes it out of stock in the same transaction.** Two chemists cannot hand out the same medicine twice, and stock cannot go below zero.
- **Time off closes the calendar.** If patients are already booked, the doctor is told how many before anything is cancelled. Those patients are notified, without the reason.
- **Patients registered at the front desk cannot sign in** until an administrator sets a password for them.
- **Prescriptions stay in the pharmacy's queue for 30 days.**

---

## What is interesting here

**One provider, one slot — proven, not asserted.** Booking is a check-then-insert, which is a textbook race. Under load the original code let 19 of 30 concurrent overlapping bookings through: 18 double-bookings on a single doctor. It now holds at exactly one, verified by a test that spins up a real SQL Server database and fires 30–50 genuinely concurrent requests through separate DI scopes. See [Concurrency](#concurrency-how-double-booking-is-prevented).

**A transactional outbox that is actually transactional.** The appointment row and the notification event it raises are written in one transaction, so a crash can never leave a booking with no notification. The relay claims work with a leased, atomic `UPDATE … OUTPUT`, so multiple worker instances never work on the same message at once.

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

[`DoubleBookingTests`](tests/Clinix.Tests.Integration/Scheduling/DoubleBookingTests.cs) runs against a throwaway SQL Server database with every migration applied. Each concurrent attempt gets its own DI scope — its own `DbContext`, its own transaction — so it has the same isolation two real HTTP requests would.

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
- **Crash recovery.** A worker that dies mid-send loses its lease when it expires, and the message returns to the pool. That makes delivery **at-least-once**. Each message records which emails and texts have already gone out, so a retry sends only what is missing; the remaining gap is a crash between a send and the commit that records it.
- **Backoff.** Failures retry with exponential backoff plus jitter (`15s × 2^n`, capped at an hour), so a downstream outage does not produce a thundering herd on recovery.
- **Dead-lettering.** After five attempts a message is stamped with `DeadLetteredAtUtc` and `LastError` rather than marked processed. Nothing is lost silently.
- **Per-message commit.** A failure late in a batch cannot cause already-delivered messages to be re-sent on the next tick.

Both workers run as `IHostedService`, so they receive a real shutdown signal and can finish in-flight work instead of being torn down mid-send.

---

## Security

- **Authorization at the service boundary.** [`AccessGuard`](Clinix.Application/Security/AccessGuard.cs) decides who may act on a given record inside the application services, so a page that forgets a check still cannot leak or change someone else's data. Pages also fail closed: `Components/Pages/_Imports.razor` applies `[Authorize]` to every routable page, and public pages opt out.
- **An audit log.** Every change to appointments, visit records, prescriptions, patient profiles, accounts and time off is logged in the same transaction as the change, by an [EF interceptor](Clinix.Infrastructure/Persistence/AuditSaveChangesInterceptor.cs) that new features cannot forget to call. Opening a visit record, prescription, appointment or patient profile is logged too, except a patient's own. Entries name the changed fields but never hold medical values, and a database trigger refuses to change or delete them.
- **Sessions that can be revoked.** Deactivating a user or changing a password rotates a security stamp, which ends that person's sessions: the next request at the latest 30 seconds later, and an open page within about a minute.
- **Guess resistance.** Five wrong passwords lock an account for 15 minutes, and sign-in and sign-up are limited to 20 attempts a minute per client address.
- **A strict content security policy.** Scripts load only from this site and no page has inline script. Responses also carry HSTS, `X-Frame-Options`, `X-Content-Type-Options`, `Referrer-Policy` and `Permissions-Policy`. Cookies are `Secure`, `HttpOnly` and `SameSite=Strict`.
- **Secrets stay out of the repository.** They come from User Secrets locally and environment variables when deployed. CI runs Gitleaks on every push.
- **PII stays out of logs.** [`Pii`](Clinix.Application/Common/Pii.cs) masks emails and phone numbers, and symptom searches are never logged.
- **Vulnerable packages fail the build.** `NuGetAudit` covers transitive packages, and Release builds treat its warnings as errors.

---

## Getting started

### With Docker

This runs the whole stack, including the database and HTTPS. Copy the settings file and fill in the blank values; each one is explained in it. Set `DEMO_DATA=true` for sample data.

```bash
cp .env.example .env
```

```bash
docker compose up -d --build
```

Open `https://localhost`. The certificate is self-signed for `localhost`, so the browser warns once. To put it on a server, see the [deployment guide](docs/DEPLOYMENT.md).

### With the .NET SDK

You need the .NET 10 SDK and a SQL Server you can reach. Settings with secrets go into User Secrets, never into `appsettings.json`:

```bash
dotnet user-secrets --project Clinix.Web set "ConnectionStrings:ClinixConnection" "Server=localhost,1433;Database=ClinixDb;User Id=sa;Password=<password>;TrustServerCertificate=True"
```

```bash
dotnet user-secrets --project Clinix.Web set "SeedAdmin:Password" "<a-strong-password>"
```

For sample data, also set `Seeding:Enabled` to `true` and `Seeding:DefaultUserPassword`. Then:

```bash
dotnet run --project Clinix.Web
```

The database is created and migrated on start. Sign in at `https://localhost:7023` with the administrator's phone number (`SeedAdmin:Phone`, `9876543210` unless you change it). The phone numbers of the sample accounts are in [`DataSeeder.cs`](Clinix.Infrastructure/Data/DataSeeder.cs).

Cookies are HTTPS-only, so the site does not work over plain HTTP. If the browser rejects the development certificate, run `dotnet dev-certs https --trust`.

### Tests

```bash
dotnet test
```

Unit tests need nothing. Integration tests start the real application against a throwaway database on the server in `CLINIX_TEST_SQL`, a connection string without a database name; without it they try LocalDB. If there is no server they skip, except in CI, where that is a failure.

---

## Project layout

| Project | Contains |
|---|---|
| `Clinix.Domain` | Entities, value objects (`DateRange`), domain events, `Result`. No dependencies. |
| `Clinix.Application` | Use-case services, DTOs, FluentValidation validators, repository and `IUnitOfWork` interfaces, PII masking. |
| `Clinix.Infrastructure` | EF Core `DbContext` and migrations, repositories, outbox relay, reminder worker, SMTP/Twilio senders. |
| `Clinix.Web` | Blazor Server components, authentication, DI composition. |
| `tests/Clinix.Tests.Unit` | Domain invariants and input rules: appointment and follow-up state machines, visit records, prescriptions, `DateRange`, passwords, phone numbers, working hours. |
| `tests/Clinix.Tests.Integration` | The running application against a real database: concurrency, access control, the audit log, dispensing, sign-in, outbox retries, and clicking through the pages. |
| `deploy`, `Dockerfile`, `docker-compose.yml` | Container image and single-server deployment. |

---

## Engineering decisions

**Why the Unit of Work owns every commit.** Repositories previously called `SaveChanges` themselves, which meant the transaction boundary depended on which repository you happened to touch — and made it impossible for a business write and its outbox row to share a transaction. Repositories now only stage changes; `IUnitOfWork` is the single commit point.

**Why `ExecuteInTransactionAsync` exists.** With `EnableRetryOnFailure` on, EF Core refuses user-initiated transactions unless the whole unit is replayable. Wrapping the transaction inside the execution strategy makes a retry re-run the entire unit — including the conflict check — rather than resuming half-applied.

**Why the conflict read uses raw ADO.NET.** A lock hint has no LINQ equivalent, and EF's result buffering under a retrying execution strategy does not cooperate with `FromSqlRaw` here. Issuing the command on EF's own connection and transaction keeps the lock semantics exact and obvious.

**Why at-least-once and not exactly-once.** Exactly-once delivery across a database and an SMTP server is not achievable without distributed transactions nobody wants. At-least-once, with a record of what was sent, is the honest design; the leasing and dead-lettering exist to make its failure modes visible.

**Why `AsyncLocal` and not `[ThreadStatic]`.** The domain-event interceptor guards against re-entrancy. An async `SaveChanges` can resume on a different thread-pool thread, so a `[ThreadStatic]` flag can leak or fail to apply. `AsyncLocal` follows the logical call, which is what the guard actually means.

---

## Known limitations and what is next

Honest list. These are known, not overlooked.

- **Partial-overlap exclusion is application-level only.** Moving to PostgreSQL would allow `EXCLUDE USING gist (provider_id WITH =, tstzrange(start_at, end_at) WITH &&)` and make overlapping appointments impossible at the storage layer.
- **Workers are hosted in the web process.** They should be a separately deployable worker service, so notification throughput scales independently of UI traffic.
- **The outbox is polled, not pushed.** A broker (RabbitMQ) would cut the up-to-10-second notification latency and remove steady-state polling.
- **Roles are a string column.** A real `Role`/`Permission`/`UserRole` model with resource-based handlers is needed for anything beyond the current five fixed roles.
- **The audit log has edges.** Lists, such as the front desk's day or the pharmacy's queue, are not logged per patient. The app's database account owns the database, so someone holding its password could remove the trigger. Entries are never deleted, so the table keeps growing.
- **No drug safety checks.** Allergies are shown to the doctor and the chemist, but nothing compares them with the prescription.
- **No billing.** Consultation fees are stored but not charged.
- **Data-protection keys are stored unencrypted in the database.** Anyone who can read the database could forge a session, so access to it has to stay restricted.
- **One instance.** Blazor Server keeps each session in the memory of one process. Several replicas would need sticky sessions, and rate limits are counted per instance.
- **No metrics or tracing.** There are health checks and JSON logs, but no OpenTelemetry yet.
