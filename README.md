# Hospital Management System

A role-based hospital management system built with ASP.NET Core 10 MVC, EF Core 10, and
PostgreSQL, covering the full patient journey — registration, the front-desk queue, vitals and
triage, consultation with an AI-assisted case summary, prescription and dispensing, billing, and
a patient-facing portal — across six roles: **Admin, Doctor, Assistant, Pharmacist,
Receptionist, and Patient.**

## Tech stack

| Layer | Technology |
|---|---|
| Framework | ASP.NET Core 10 MVC (.NET 10) |
| ORM | Entity Framework Core 10 |
| Database | PostgreSQL (EF Core 10 + Npgsql; `btree_gist`, `xmin`, `jsonb`, advisory locks) |
| Auth | Cookie authentication (non-persistent 30m sliding, `SecurityStamp` revocation), BCrypt, 5-attempt lockout, rate limiting, global fallback policy |
| Real-time | SignalR (live queue updates, deterioration alerts, auto-rejoin on reconnect, streamed AI token output) |
| AI | Gemini / Groq / Anthropic (bounded `Channel<T>` background arrival worker, opaque PHI scrubbing, priority-ordered failover) |
| Payments | bKash Tokenized Checkout API (pre-capture `PaymentIntent` verification, reconciliation flagging, append-only Refund/Reversal ledger) |
| Operational Clock | `IHospitalClock` / `HospitalClock` (Asia/Dhaka UTC+6, DST-safe conversion, 15-minute slots) |
| Secrets | PostgreSQL-persisted ASP.NET Data Protection (`DataProtectionKeys`), .NET user-secrets (DB password, `PrescriptionSecurity:SecretKey`, `Bkash:*`) |
| Testing | xUnit (**387 tests**: unit, real PostgreSQL concurrency/constraint tests on `HospitalDB_Test`, and Production `WebApplicationFactory` HTTP security tests) |

## Features by role

- **Receptionist** — front-desk operational overview dashboard (`/Reception`), patient registration (with optional portal login issuance & one-click portal password reset), appointment booking with any doctor (plus 1-click OPD Consultation Fee billing on completed visits), admissions and bed assignment (with automatic bed-charge calculation across transfers & printable clinical Discharge Summary), surgical operation scheduling & cancellation (`/Operations`), billing and payment collection.
- **Assistant** — a single doctor's chamber queue, vitals recording with automatic NEWS2 triage scoring and physiological range validation, live acuity-weighted dynamic queue re-ranking with starvation prevention, sending patients in to the consultation room with real-time SignalR notifications.
- **Doctor** — a scoped consultation queue (own patients only) with live Estimated Wait Times (EWT), an integrated **Clinical Cockpit** (`/DoctorDashboard/Cockpit`) featuring an inline SVG $\Delta\text{NEWS2}$ longitudinal deterioration sparkline (with $\ge 2$ pt / 12h rapid deterioration alerts), an AI-generated pre-visit case summary with Accept/Edit/Reject review, surgical operation bookings (`/Operations/Create`), and prescriptions — with an Anatomical Therapeutic Chemical (ATC) classification graph and deterministic safety net (beta-lactam cross-reactivity, high-risk drug-drug interaction matrix, duplicate therapy, stock substitution, pediatric dose), and HMAC-signed tamper-proof prescriptions & AI-translated Bangla patient instruction sheets.
- **Pharmacist** — dedicated **Pharmacy Sales & Operations Dashboard** (`/PharmacyDashboard` with date-range filters, Paid/Partially Paid/Unpaid/Unbilled breakdowns, payment-method splits, pending queue, top meds, FEFO near-expiry & low-stock alerts), flexible day-based & per-medicine partial dispensing (`DispensedQuantity` preserving HMAC QR integrity), atomic 1-step Outpatient Counter POS settlement (Cash/Card/bKash → Paid `Bill` + SHA-256 hash-chained ledger) & Inpatient admission-bill deferral, First-Expired, First-Out (FEFO) batch allocation (`MedicineBatches`), and hard lockout against dispensing expired drugs.
- **Patient** — a self-service portal: own appointments, records, prescriptions, and bills. Direct doctor appointment self-booking and rescheduling with 15-minute slot calendar (`/Portal/Book`), doctor directory (`/Portal/Doctors`), bKash online bill payment (`/Bkash/Pay`), and pediatric dependent family account management (switching between primary patient and children). Never another patient's (guaranteed by claims-based IDOR isolation). Public `/Verify/Prescription` endpoint allows anti-forgery validation of printed prescriptions via HMAC-SHA256 QR scan.
- **Admin** — staff and role management (with per-doctor OPD `ConsultationFee` & archived staff/patient recovery views), AI provider configuration, bKash Payment Reconciliation console (`/Bills/Reconciliation` with gateway re-query & audit resolution), and a reporting dashboard (revenue, occupancy, appointment volume, triage mix, AI governance, prescription safety net, top medicines, FEFO 30-day near-expiry batch monitor, and a one-click SHA-256 Ledger Integrity verification tool).

See [docs/SYSTEM-GUIDE.md](docs/SYSTEM-GUIDE.md) for the all-in-one comprehensive system specification, [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for architecture and data flows, and [docs/DEFENSE-NOTES.md](docs/DEFENSE-NOTES.md) for a demo walkthrough script and viva defense questions.

## Setup (clean clone)

**Prerequisites:** .NET 10 SDK, PostgreSQL running locally (or reachable), `dotnet-ef` tool
(`dotnet tool install --global dotnet-ef` if not already installed).

1. **Create the database.** Any empty PostgreSQL database works — the migrations create every
   table.

2. **Configure the connection string via user-secrets** (never commit it to
   `appsettings.json` — see [Configuration and secrets](#configuration-and-secrets) below):

   ```bash
   dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=HospitalDB;Username=postgres;Password=<your-password>"
   ```

3. **Apply migrations:**

   ```bash
   dotnet ef database update
   ```

4. **Seed demo data.** This is a CLI flag, not an HTTP endpoint — it can't be triggered by a
   stray click during a live demo, and it's idempotent (safe to re-run any time to reset to a
   known-good state):

   ```bash
   dotnet run -- --seed-demo
   ```

5. **Run the app:**

   ```bash
   dotnet run
   ```

   Open the URL printed on startup (`http://localhost:5004` by default) and go to `/Auth/Login`.

### Configuration and secrets

- The Postgres connection string, `PrescriptionSecurity:SecretKey` (≥32 random bytes, Base64),
  and bKash sandbox credentials all belong in `dotnet user-secrets` — `appsettings.json` holds
  placeholders only:

  ```bash
  dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=localhost;Port=5432;Database=HospitalDB;Username=postgres;Password=<your-password>"
  dotnet user-secrets set "PrescriptionSecurity:SecretKey" "<base64-32+-byte-random-key>"
  dotnet user-secrets set "BKash:BaseUrl" "https://tokenized.sandbox.bka.sh/v1.2.0-beta"
  dotnet user-secrets set "BKash:AppKey" "<key>"
  dotnet user-secrets set "BKash:AppSecret" "<secret>"
  dotnet user-secrets set "BKash:Username" "<username>"
  dotnet user-secrets set "BKash:Password" "<password>"
  ```
- AI provider API keys (Gemini/Groq/Anthropic) are stored encrypted in PostgreSQL via
  ASP.NET Data Protection keys persisted in the `DataProtectionKeys` table.
- Without any AI provider configured, every feature still works except live AI generation — the
  seeded demo data includes one pre-generated case summary specifically so the Accept/Edit/Reject
  review workflow can still be demonstrated offline.

## Demo credentials

**One-click login** (Development environment only, no password — `/Auth/Login` has a button per
role):

| Role | Username |
|---|---|
| Admin | `admin` |
| Doctor | `drmock` |
| Assistant | `mock-assistant` |
| Pharmacist | `pharmacistmock` |
| Receptionist | `reception1` |
| Patient | `PT-202610-0001` |

**Real username/password accounts** — needed to demonstrate two doctors (or two assistants)
signed in simultaneously, and to log in as a patient:

| Role | Username | Password |
|---|---|---|
| Doctor (2nd) | `dr2` | `Passw0rd!` |
| Assistant (2nd, assigned to dr2) | `assistant2` | `Passw0rd!` |
| Pharmacist (2nd) | `pharmacist2` | `Passw0rd!` |
| Receptionist (2nd) | `reception2` | `Passw0rd!` |
| Patient | *(see Patients list for exact UHID)* | `Patient@123` |

Six seeded patients have a portal login issued: Rahim Uddin, Fatema Begum, Karim Sheikh, Nasrin
Akter, Abdul Kader, and Rupa Chakma. Their username is their UHID (format `PT-yyyyMM-NNNN`,
month-dependent) — look it up in the Patients directory after seeding, or re-run
`dotnet run -- --seed-demo` and read it off the console summary.

Additionally, pediatric dependent accounts are linked to family accounts:
- Rahim Uddin (`PT-202610-0001`): Father and guardian of Ayan Uddin (`baby1`).
- Fatema Begum: Mother and guardian of Zara Begum (`baby2`).

## Security & Concurrency Guarantees

- **Cryptographic Hash-Chained Financial Ledger:** Billing records append-only `PaymentTransaction` rows (`Payment`, `Refund`, `Reversal` with `ReferenceTransactionId`) linked via canonical JSON SHA-256 (`PreviousHash` + `RowHash`), microsecond-truncated UTC timestamps, and serialized across concurrent bills via `pg_advisory_xact_lock(994201)`. `/Reports` streams ledger verification via `AsAsyncEnumerable()`.
- **Pre-Capture bKash Payment Verification:** `BkashController` persists `PaymentIntent` before redirecting, checks ownership/IDOR & `Pending` state *before* calling `ExecutePaymentAsync`, validates invoice/currency/intent/amount, flags post-capture conflicts as `PendingReconciliation`, and matches `23505` on `ix_payment_transactions_transaction_id` for idempotency.
- **Database Integrity & Concurrency:** `DeleteBehavior.Restrict` across clinical & financial FKs, 23 PostgreSQL `CHECK` constraints, `jsonb` payloads, E.164 `varchar(20)` phones, soft-delete filters on `Patient`/`User` (with Admin restore UI), filtered unique indexes (`ix_appointments_doctor_slot_active`, `ix_admissions_patient_active`, `ix_bed_transfers_*`, `ix_bill_items_*`), hot-path composite indexes (`Prescriptions`, `Bills`, `Admissions`), `btree_gist` non-overlapping appointment exclusion (`ex_appointments_doctor_no_overlap`), and `xmin` row versions on `Appointment`, `Bill`, `MedicineBatch`, and `Prescription`.
- **Runtime Performance:** Brotli/Gzip response compression (`EnableForHttps`), `AddDbContextPool` (pool size 128), SQL-side dashboard aggregation, `.AsNoTracking()` + `.AsSplitQuery()` on multi-collection read paths, short-TTL `IMemoryCache` lookup caching (`LookupCacheService`), and lazy/authenticated-only frontend assets.
- **FEFO Pharmacy Row Locking:** `IPharmacyDispenseService` locks PostgreSQL batches with `SELECT ... xmin ... FOR UPDATE` inside a transaction (blocking expired stock and preventing concurrent oversells).
- **Session Revocation, Lockout & Ops Hardening:** PostgreSQL-persisted `DataProtectionKeys`, `User.SecurityStamp` validation in `OnValidatePrincipal`, 5-attempt/15m account lockout, `MustChangePassword` on newly issued patient portal logins (plus a topbar Change Password link), doctor-assistant soft-archive fallback & stamp rotation, dummy `BCrypt.Verify` timing guard, rate limiting (`auth-login` / `verify-rx`), security headers/CSP, `UseForwardedHeaders`, and `/health`.
- **Opaque PHI Scrubbing & Background AI Worker:** `PhiScrubber` emits opaque tokens (`[PATIENT]`, `[EMERGENCY_CONTACT]`, `[GUARDIAN]`, `[MRN-REDACTED]`) — never transmitting UHIDs — and arrival summaries run through a bounded `Channel<ArrivalSummaryJob>` + `BackgroundService` (`ArrivalSummaryWorker`).

## Running tests

```bash
dotnet test
```

**387 automated xUnit tests** (including real PostgreSQL concurrency/constraint tests against `HospitalDB_Test` and `WebApplicationFactory<Program>` HTTP security tests in `Production` mode) cover:
- **Cryptographic Ledger Integrity:** Genesis SHA-256 block calculation, chain hash propagation, valid chain verification, and tamper detection flagging modified historical transactions.
- **Hierarchical ATC Graph & DDI:** Beta-lactam tree traversal (penicillin allergy catching amoxicillin and ampicillin) and drug-drug interaction matrix checks (Warfarin + Ibuprofen/Naproxen).
- **Dynamic Acuity Queue & $\Delta\text{NEWS2}$:** Priority score aging formula, starvation prevention, live EWT estimation, and longitudinal $\Delta\text{NEWS2} \ge 2$ deterioration detection within 12 hours.
- **FEFO Inventory & Expiry Protection:** Earliest-expiry batch consumption, partial multi-batch deductions, expired batch lockout, and near-expiry alerting.
- **HMAC Anti-Forgery & Verification:** Cryptographic token signing, tamper rejection, expired token rejection, and valid token payload decoding.
- **Multi-Resource Surgical Operations:** Surgeon schedule collision detection, operating theatre double-booking prevention, and post-op ICU/Cabin bed reservation.
- **NEWS2 Triage & Boundaries:** 65 parameter boundary tests and physiological input range validation rules.
- **Privacy & Sanitization:** PHI scrubbing and rehydration round trips with whole-word regex boundaries, AI stream sanitization, citation deduplication, and hallucinated citation stripping.
- **AI Infrastructure:** Priority-ordered fallback chains and provider connectivity ping diagnostics (Gemini, Groq, Anthropic).
- **Prescription Safety Net:** Deterministic checks for duplicate therapies, generic/brand allergy contraindications, active medication windows, stock substitutions, and pediatric doses.
- **Billing & Accounting:** Subtotals, net totals, zero-net discounts, and immutable `PaymentTransaction` ledger derivations.
- **Hospital Clock & Timezones:** Asia/Dhaka UTC+6 timezone conversions, start/end of day boundaries, and slot alignment.
- **EF Core & Database Concurrency:** Filtered unique indexes and PostgreSQL `xmin` optimistic concurrency tokens on appointments and bills.
- **Clinical Workflows:** Doctor Clinical Cockpit integration, $\Delta\text{NEWS2}$ radar, and pharmacy atomic inventory dispensing.
- **Patient Portal & Scheduling:** 15-minute slot generation, direct patient booking, rescheduling, cancellations, and pediatric dependent family account IDOR isolation.
- **bKash Payment Gateway:** Token grant caching, payment creation, callback verification, payment execution, and transaction ledger logging.
- **Access Control & Security:** Strict role-based and claims-based authorization across Doctor, Assistant, Receptionist, Patient, and Admin endpoints.

See [docs/DEFENSE-NOTES.md](docs/DEFENSE-NOTES.md) for what each suite is actually proving and why.

## Project structure

```
Controllers/    One controller per resource (Patients, Appointments, Bills, Bkash, DoctorDashboard, Operations, Portal, Verify, ...)
Models/         EF Core entities (23 tables) + ViewModels/ and Dto/ for typed view payloads
Services/       Business logic (BillingService, PharmacyDispenseService, AdmissionService, OperationSchedulingService, ConsultationService, ClinicalAccessService, LedgerIntegrityService, ArrivalSummaryWorker, PHI scrubbing, AI spine, DoctorScheduleService, AtcClassificationGraph, AcuityQueueService, PrescriptionSecurityService, BkashPaymentService, HospitalClock)
Hubs/           SignalR hubs (live queue updates, deterioration alerts, streamed AI output)
Views/          Razor views, one folder per controller
Migrations/     EF Core migration history
tests/          xUnit test project (387 tests, excluded from the web project's build via a Compile Remove)
docs/           ER diagram, architecture diagrams, comprehensive system guide, and defense preparation notes
```

## Documentation

- [docs/SYSTEM-GUIDE.md](docs/SYSTEM-GUIDE.md) — master comprehensive system specification, workflows, and module reference (the single all-in-one document)
- [docs/FRONTEND.md](docs/FRONTEND.md) — comprehensive frontend architecture, design tokens, SignalR real-time hubs, interactive booking engines, specialized clinical workstations, and print media rules
- [docs/ER-DIAGRAM.md](docs/ER-DIAGRAM.md) — all 23 domain database tables (including `MedicineBatches`, `OperatingTheatres`, `PaymentIntents`, `DataProtectionKeys`, and activated `Operations`), schema attributes, and relationships
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — system layering, cryptographic ledger, graph algorithms, dynamic queues, AI spine sequence, and scheduling concurrency
- [docs/DEFENSE-NOTES.md](docs/DEFENSE-NOTES.md) — rehearsable demo script, anticipated viva questions with grounded technical answers, and known limitations stated up front
