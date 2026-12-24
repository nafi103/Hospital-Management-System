# Architecture

Layering, the AI spine's actual request/response sequence, the authorization model, financial transaction flow, and clinical scheduling guarantees — all traced from the running code.

## 1. Layers

```mermaid
flowchart TB
    Browser["Browser<br/>(Razor views, Bootstrap, vanilla JS)"]

    subgraph App["ASP.NET Core 10 MVC"]
        Controllers["Controllers<br/>(Patients, Appointments, DoctorDashboard, Bills, Bkash, Portal, Operations, Verify, ...)"]
        Services["Services<br/>(BillingService, PharmacyDispenseService, AdmissionService, OperationSchedulingService,<br/>ConsultationService, ClinicalAccessService, LedgerIntegrityService, ArrivalSummaryWorker,<br/>PhiScrubber, AiProviderResolver, ClinicalAiService, PrescriptionSafetyChecker,<br/>AtcClassificationGraph, PrescriptionSecurityService, AcuityQueueService,<br/>News2Calculator, DoctorScheduleService, BkashPaymentService, ApiKeyProtector, IHospitalClock)"]
        Hubs["SignalR Hubs<br/>(NotificationHub, AiStreamHub)"]
    end

    EFCore["EF Core 10<br/>(ApplicationDbContext)"]
    DB[("PostgreSQL 18")]

    AiProviders["External AI providers<br/>(Gemini / Groq / Anthropic)"]
    BkashGateway["External Payment Gateway<br/>(bKash Tokenized Checkout API)"]

    Browser -- "HTTP (forms, fetch)" --> Controllers
    Browser <-- "WebSocket (live updates, AI token stream)" --> Hubs
    Controllers --> Services
    Controllers --> EFCore
    Services --> EFCore
    Hubs --> Services
    EFCore --> DB
    Services -- "scrubbed text only" --> AiProviders
    Services -- "REST (tokenized checkout)" --> BkashGateway
```

Every controller talks to `ApplicationDbContext` directly for straightforward CRUD — there is no
repository layer, which is a deliberate scope decision, not an oversight: with one DbContext and no
second data source, a repository would only add indirection. The `Services/` layer exists for logic
that either has real business rules (`News2Calculator`, `PhiScrubber`, `PrescriptionSafetyChecker`),
coordinates external vendor APIs (`ClinicalAiService`, `BkashPaymentService`), handles scheduling algorithms
(`DoctorScheduleService`), or is cross-cutting (`ApiKeyProtector`, `DemoDataSeeder`, `HospitalClock`).

## 2. The AI spine — end-to-end sequence

This is the flow behind the "Generate Case Summary" button on a patient's chart, traced from
`Services/ClinicalAiService.cs`, `Controllers/AiReviewController.cs`, and `Hubs/AiStreamHub.cs`.
The critical property it's designed to demonstrate: **the AI never writes to a clinical table.**
It produces exactly one thing — an `AiSuggestion` row — and every path out of that row back into
clinical data requires a human action taken through the *ordinary* clinical forms, not an
automated conversion.

```mermaid
sequenceDiagram
    actor Doctor
    participant Browser
    participant Hub as AiStreamHub
    participant Ctrl as AiReviewController
    participant Svc as ClinicalAiService
    participant Cache as IMemoryCache
    participant Scrub as PhiScrubber
    participant Resolver as AiProviderResolver
    participant Provider as AI Provider (Gemini/Groq/Anthropic)
    participant DB as PostgreSQL

    Doctor->>Browser: Click "Generate Case Summary"
    Browser->>Hub: JoinStream(streamId)
    Browser->>Ctrl: POST GenerateCaseSummary(patientId, streamId)
    Ctrl->>Svc: GenerateCaseSummaryAsync(patientId, userId, streamId)

    Svc->>DB: Load patient + last 10 MedicalRecords + PatientAllergies + latest PatientVital + active Prescriptions
    Svc->>Cache: Check composite timestamp key (counts + latest UpdatedAt/CreatedAt ticks)
    alt Cache Hit
        Cache-->>Svc: cached ScrubResult (scrubbed text + reversal map)
    else Cache Miss
        Svc->>Scrub: Scrub(aggregated clinical profile, patient)
        Scrub-->>Svc: pseudonymized text + reversal map
        Svc->>Cache: Store ScrubResult with composite key
    end

    Svc->>Resolver: GetOrderedProvidersAsync()
    Resolver->>DB: Load enabled AiProviderSettings (by Priority)
    Resolver-->>Svc: ordered [(provider, decrypted key, model)]

    loop until a provider succeeds or all are exhausted
        Svc->>Provider: StreamAsync(scrubbed prompt)
        Provider-->>Svc: token chunks
        Svc->>Scrub: Rehydrate(chunk buffer, map)
        Svc->>Hub: ReceiveChunk(rehydrated delta)
        Hub-->>Browser: live token stream (real patient name, not the pseudonym)
    end

    Svc->>Svc: Validate [[rec:id]] citations against real record ids<br/>(drop any hallucinated id)
    Svc->>DB: INSERT AiSuggestion (Verdict = Pending)
    Svc->>Hub: StreamComplete(suggestionId)
    Ctrl-->>Browser: { suggestionId }

    Doctor->>Ctrl: POST Accept / Edit / Reject
    Ctrl->>DB: UPDATE AiSuggestion.Verdict (+ ReviewedById, ReviewedAt)
    Note over DB: Accept/Edit/Reject touch ONLY the AiSuggestion row.<br/>No MedicalRecord or Prescription is created automatically -<br/>if the doctor acts on what they read, they write it<br/>themselves through the normal clinical forms.
```

Two details worth being able to explain unprompted:

- **Rehydration runs over the full raw buffer every time**, not a truncated prefix — a pseudonym
  occurrence or citation tag can straddle a streaming chunk boundary, and `Replace` needs every character of a
  match to recognize it. What's withheld from the browser instead is a trailing margin of output
  characters sized to the longest pseudonym in play, reinforced with a **stateful lookahead buffer** that
  detects and holds back unclosed bracket sequences (`[` or `[[`). This guarantees that incomplete pseudonyms
  (`[PATIENT_NAME]`) or citation anchors (`[[rec:12]]`) are never emitted prematurely across chunk boundaries.
- **Provider fallback is a priority-ordered list, not a hardcoded pair.** `AiProviderResolver`
  reads `AiProviderSettings` (admin-managed, encrypted keys) in priority order; the first provider
  gets one retry on a transient failure, every other provider in the chain gets one attempt before
  the service gives up and reports "all providers unavailable." Adding a new vendor is
  `IAiTextProvider` + a DI registration — no branching on provider type anywhere else.

This whole sequence — scrub, resolve providers, stream, rehydrate, persist as a Pending
`AiSuggestion` — is factored into one shared private method (`RunProviderStreamAsync`) that both
`GenerateCaseSummaryAsync` and `GeneratePatientInstructionsAsync` call. The two callers differ only
in what context they build beforehand (a patient's comprehensive clinical profile vs. one
prescription's medicines) and what they do with the finished text afterward (citation validation
and a `MedicalRecord`-scoped payload vs. a plain narrative with no citations, targeting a
`Prescription` via `AiSuggestion.TargetEntityId`). Adding a third AI feature means writing a third
caller, not reimplementing the streaming/fallback logic again.

## 3. Authorization model

```mermaid
flowchart TD
    Request["Incoming request"] --> Auth{"Authenticated?"}
    Auth -- "No" --> Fallback["Global FallbackPolicy:<br/>RequireAuthenticatedUser()"]
    Fallback --> AllowAnon{"[AllowAnonymous]?<br/>(Auth controller, Home/Error)"}
    AllowAnon -- "Yes" --> Serve["Serve request"]
    AllowAnon -- "No" --> Redirect["302 -> /Auth/Login"]

    Auth -- "Yes" --> RoleCheck{"[Authorize(Roles=...)]<br/>on class AND action?"}
    RoleCheck -- "Both must match -<br/>ASP.NET Core ANDs them" --> RoleOk{"Role in every<br/>attribute's list?"}
    RoleOk -- "No" --> Denied["302 -> /Auth/AccessDenied"]
    RoleOk -- "Yes" --> Identity{"Controller needs the<br/>caller's own identity?<br/>(Portal, Vitals, Cockpit, ...)"}

    Identity -- "No" --> Serve
    Identity -- "Yes" --> Resolve["Resolve Patient/Doctor via<br/>UserId claim - never a route id"]
    Resolve --> Serve
```

Key principles of the authorization implementation:

- **The fallback policy inverts the framework default.** ASP.NET Core is opt-in by default — a
  controller with no `[Authorize]` is anonymous. `Program.cs` sets a global `FallbackPolicy` of
  `RequireAuthenticatedUser()`, so the default flips to opt-out: every endpoint requires a signed-in
  user unless explicitly marked `[AllowAnonymous]`. Before this existed, `StaffController` and
  `MedicinesController` were reachable by an anonymous `GET` — confirmed live, not theoretical.
- **Stacked `[Authorize(Roles=...)]` attributes are ANDed, not overridden.** A class-level
  attribute of `Doctor,Pharmacist,Admin` and a method-level attribute adding `Patient` do **not**
  combine into a wider set — the method's attribute is evaluated in addition to the class's, so
  `Patient` is still excluded unless the class-level attribute itself is widened. Narrowing happens with
  *extra* per-action attributes added to an already-wide class attribute, never the reverse.
- **Role membership is necessary but not sufficient for patient-scoped data.** `[Authorize(Roles =
  "Patient")]` proves the caller is *a* patient, not *which* patient. `PortalController` resolves
  the caller's primary `Patient` row and any linked dependents from the `UserId` claim set at login
  (`AuthController.SignInUserAsync`). Allowed access is strictly bounded to `[primaryPatient.Id, ...dependents.Select(d => d.Id)]`.
  A route or query-string `id` is never trusted for ownership.
- **Role-tailored clinical dashboards:**
  - `DoctorDashboardController` & Clinical Cockpit: Restricted to `Doctor`. Enforces that active consultations belong strictly to the authenticated clinician (`DoctorId == doctorId`), preventing clinicians from intercepting each other's active chamber consultations.
  - `ReceptionController`: Restricted to `Receptionist`, aggregating hospital-wide daily queue counts, bed occupancy, active admissions, and unpaid billing balances.
- **SignalR Hubs enforce strict identity isolation and role gating.**
  - `AiStreamHub`: Annotated with `[Authorize(Roles = "Doctor")]`. Clients can only join a stream group when the doctor's authenticated identity matches the clinician initiating the AI streaming pipeline.
  - `NotificationHub`: Enforces `[Authorize]`. On connection, callers are strictly assigned to their personal user group `user_{userId}` derived from authentication claims, preventing users from arbitrarily subscribing to other users' private notification channels.

## 4. Financial Integrity & Payment Gateway

```mermaid
flowchart LR
    Payment["Cashier / Patient Payment<br/>(Cash or bKash Online)"] --> ConcurrencyCheck{"PostgreSQL xmin<br/>Concurrency Check"}
    ConcurrencyCheck -- "Conflict Detected" --> ConcurrencyException["DbUpdateConcurrencyException<br/>(Transaction Rolled Back)"]
    ConcurrencyCheck -- "Token Match" --> BalanceVerify{"Dynamic Balance Check<br/>(NetTotal - Sum(Tx))"}
    BalanceVerify -- "Exceeds Balance" --> OverpayAbort["Reject Over-Payment<br/>(Transaction Rolled Back)"]
    BalanceVerify -- "Valid Amount" --> LedgerInsert["INSERT PaymentTransaction<br/>(Immutable Ledger Row)"]
    LedgerInsert --> BillUpdate["Update Bill.PaidAmount<br/>& Recalculate Totals"]
```

- **Cryptographic Hash-Chained Financial Ledger:** Every collection, refund, or reversal writes an append-only `PaymentTransaction` row (`TransactionType`: `Payment`, `Refund`, `Reversal`; `ReferenceTransactionId` for compensating entries) using unambiguous canonical JSON SHA-256 framing (including `Notes`, `TransactionType`, `ReferenceTransactionId`, and microsecond-truncated UTC timestamps). Appends across different bills are serialized with PostgreSQL `pg_advisory_xact_lock(994201)`. `/Reports` streams ledger verification via `AsAsyncEnumerable()`.
- **Pre-Capture bKash Checkout (`PaymentIntent`):** `BkashController.Pay` persists a `PaymentIntent` before redirecting. `Callback` verifies ownership/IDOR and `Pending` status *before* calling `ExecutePaymentAsync`, validates invoice/currency/intent/amount, flags post-capture conflicts as `PendingReconciliation`, and handles idempotency via `PostgresException` `23505` on `ix_payment_transactions_transaction_id`. `BkashPaymentService.GrantTokenAsync` uses `SemaphoreSlim` double-checked locking with `QueryPaymentAsync` timeout reconciliation.
- **Session Revocation, Rate Limiting & DataProtection:** Cookie authentication uses `HttpOnly`, `SameSite=Lax`, env-aware `SecurePolicy`, 30-min non-persistent sliding expiry, and `OnValidatePrincipal` `SecurityStamp` validation (30s `IMemoryCache`). DataProtection keys persist in PostgreSQL `DataProtectionKeys`. Rate limiting protects `/Auth/Login` (`10/min/IP`) and `/Verify/Prescription` (`30/min/IP`), paired with 5-failure/15m account lockout and dummy `BCrypt.Verify` timing guard.
- **PostgreSQL `xmin` Concurrency Tokens:** `Bill` and `Appointment` entities utilize PostgreSQL's internal `xmin` system column mapped via EF Core's `IsRowVersion()`. If two cashiers record payments simultaneously, or a cashier and an online patient pay concurrently, the second commit fails with a `DbUpdateConcurrencyException`, triggering an immediate transaction rollback and alerting the user before any balance corruption occurs.

## 5. Clinical Safety Net & Algorithmic Systems

- **Hierarchical ATC Classification DAG Engine & DDI Matrix:**
  - `AtcClassificationGraph` models medicines using the WHO Anatomical Therapeutic Chemical classification tree as an in-memory Directed Acyclic Graph (DAG).
  - Traverses ancestor nodes in $O(1)$ or $O(\text{depth})$ time to catch drug-class cross-reactivity (e.g. a documented Penicillin allergy instantly catches Amoxicillin and Ampicillin via the shared beta-lactam parent node).
  - Cross-references prescribed items against a deterministic high-risk clinical DDI matrix (e.g. Warfarin + NSAIDs, Sildenafil + Nitrates) with zero external AI latency.
- **Dynamic Acuity-Weighted Queue with Starvation Prevention (Aging Algorithm):**
  - Order is governed by: $\text{PriorityScore} = (W_{\text{acuity}} \times \text{NEWS2}) + (W_{\text{wait}} \times \text{MinutesWaited})$.
  - Deteriorating patients are fast-tracked while linear time-aging ensures low-acuity walk-ins are never indefinitely starved. Real-time updates and live Estimated Wait Times (EWT) are broadcast via `NotificationHub`.
- **$\Delta\text{NEWS2}$ Longitudinal Deterioration Radar:**
  - Evaluates rate of physiological deterioration across consecutive vitals readings.
  - Renders an inline SVG sparkline in the Clinical Cockpit and fires automated alert banners if a patient's NEWS2 score increases by $\ge 2$ points within 12 hours.
- **FEFO (First-Expired, First-Out) Pharmacy Batch Allocation:**
  - `MedicineBatch` sub-entity models manufacturing batches with individual expiry dates and quantities.
  - Dispensing applies a greedy algorithm deducting stock from the earliest-expiring non-expired batch first.
  - Dispensing of expired stock is strictly blocked at the transaction level, and the Admin dashboard flags batches within 30 days of expiration.
- **HMAC-Signed QR Code Verification Service:**
  - Prescriptions and Bangla Instruction Sheets are stamped with an SVG QR code containing an `HMAC-SHA256` signature generated with a secret server key.
  - Public `/Verify/Prescription?token=...` endpoint validates the cryptographic token without authentication to confirm prescription authenticity and prevent forgery.
- **Multi-Resource Surgical Theatre Scheduling:**
  - `OperationsController` books surgical procedures by simultaneously validating three hard constraints:
    1. Surgeon availability (no overlapping clinic appointments in `DoctorScheduleService` or concurrent surgeries).
    2. Operating Theatre room availability.
    3. Automatic earmarking of an unoccupied `ICU` or `Cabin` recovery bed via `BedTransfers`.
- **Preventing Clinical History Data Loss (Restrict Deletions):**
  - `PrescriptionItem.Medicine` is configured with `DeleteBehavior.Restrict` in EF Core and enforced with pre-flight checks in `MedicinesController.DeleteConfirmed`. A formulary medicine cannot be deleted if historical prescription records reference it, eliminating cascade deletion hazards that could silently purge historic patient charts.
  - Inpatient admissions linked to billing invoices cannot be deleted (`_context.Bills.AnyAsync(b => b.AdmissionId == id)`), preventing unhandled foreign key crashes and protecting accounting audit trails.

