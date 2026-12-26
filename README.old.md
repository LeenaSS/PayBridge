# PayBridge – Observable Payment Processing Microservices

PayBridge is a distributed payment processing system built with **C# / ASP.NET Core 9**, **PostgreSQL + EF Core**,
**RabbitMQ**, **Redis**, **gRPC** and **OpenTelemetry**. It focuses on reliability (transactional outbox,
idempotency, retries, circuit breakers, dead-lettering) and production-grade observability (distributed
tracing across REST, gRPC, HTTP, RabbitMQ and SQL, custom metrics, structured logs, health checks).

```bash
docker compose up --build
```

Then open Swagger at **http://localhost:5000/swagger**, create a payment, and follow it in
**Jaeger (http://localhost:16686)** and **Grafana (http://localhost:3000)**.

---

## Contents

1. [Architecture](#1-architecture)
2. [Payment lifecycle](#2-payment-lifecycle)
3. [Project structure](#3-project-structure)
4. [Database design](#4-database-design)
5. [API documentation](#5-api-documentation)
6. [Messaging topology](#6-messaging-topology)
7. [Resilience](#7-resilience)
8. [Observability](#8-observability)
9. [Running with Docker](#9-running-with-docker)
10. [Testing](#10-testing)
11. [Service Level Objectives](#11-service-level-objectives)
12. [Incident runbook: payment provider outage](#12-incident-runbook-payment-provider-outage)
13. [PII and data governance](#13-pii-and-data-governance)
14. [Observability cost at 1,000 payments/minute](#14-observability-cost-at-1000-paymentsminute)
15. [Design decisions and trade-offs](#15-design-decisions-and-trade-offs)
16. [AI tools used](#16-ai-tools-used)

---

## 1. Architecture

```mermaid
flowchart LR
    client([Client / Swagger / Postman])

    subgraph app [Application services - one container each]
        api[Payment Management API<br/>REST · EF Core · outbox relay]
        proc[Payment Processing Service<br/>RabbitMQ consumer · Polly]
        fraud[Fraud Detection Service<br/>gRPC mock]
        provider[Payment Provider<br/>HTTP mock PSP]
        webhook[Webhook Receiver<br/>REST · dedupe · outbox relay]
        settle[Settlement Service<br/>BackgroundService consumer]
        migrator[[db-migrator<br/>one-shot]]
    end

    subgraph infra [Infrastructure]
        pg[(PostgreSQL)]
        redis[(Redis)]
        mq{{RabbitMQ<br/>paybridge.events}}
    end

    subgraph obs [Observability]
        otel[OpenTelemetry Collector]
        jaeger[Jaeger]
        prom[Prometheus]
        graf[Grafana]
    end

    client -- REST --> api
    api -- SQL tx: payment + history + outbox --> pg
    api -- idempotency keys, merchant cache, kill-switch --> redis
    api -- PaymentInitiated --> mq
    mq -- payment.initiated --> proc
    proc -- gRPC CheckPayment --> fraud
    proc -- HTTP POST /api/charges --> provider
    proc --> pg
    proc -- kill-switch --> redis
    provider -. signed HTTP webhook (async) .-> webhook
    webhook -- SQL tx: inbox + payment + outbox --> pg
    webhook -- dedupe fast path --> redis
    webhook -- PaymentCompleted / PaymentFailed --> mq
    mq -- payment.completed --> settle
    settle -- settlement_records --> pg
    migrator -- migrations + seed --> pg

    app -. OTLP traces + metrics .-> otel
    otel --> jaeger
    otel -- :8889 --> prom
    mq -. :15692 .-> prom
    prom --> graf
    jaeger --> graf
```

| Service | Container | Port (host) | Responsibility |
|---|---|---|---|
| Payment Management API | `payment-api` | 5000 | Payment CRUD, validation, status, history, filtering/paging, idempotency, merchant config, settlements query, kill-switch; outbox relay |
| Payment Processing | `processing-service` | 5001 (health) | Consumes `PaymentInitiated`; fraud check (gRPC) → provider charge (HTTP) with retries, timeouts, circuit breakers |
| Fraud Detection (mock) | `fraud-service` | 5002 (health), 5012 (gRPC) | Rules engine returning approve/review/reject + risk score |
| Payment Provider (mock) | `payment-provider` | 5004 | Simulated PSP, idempotent charges, async signed webhooks (sometimes duplicated) |
| Webhook Receiver | `webhook-receiver` | 5003 | Verifies HMAC, deduplicates, updates payment, emits `PaymentCompleted`/`PaymentFailed` |
| Settlement Consumer | `settlement-service` | 5005 (health) | BackgroundService persisting settlement records (fees, T+1 date) |
| Migrator | `db-migrator` | – | Applies EF Core migrations + seed data, then exits |

**Communication styles used:** REST (client → API, provider → webhook), gRPC (processing → fraud),
HttpClient (processing → provider, provider → webhook), RabbitMQ (all lifecycle events), plus PostgreSQL and Redis.

---

## 2. Payment lifecycle

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant A as Payment API
    participant DB as PostgreSQL
    participant R as Redis
    participant Q as RabbitMQ
    participant P as Processing
    participant F as Fraud (gRPC)
    participant PSP as Provider (HTTP)
    participant W as Webhook Receiver
    participant S as Settlement

    C->>A: POST /api/payments (Idempotency-Key)
    A->>R: GET/SET NX idempotency key
    A->>DB: TX: payment(Pending) + history + outbox(PaymentInitiated)
    A-->>C: 201 Created (Pending)
    A->>Q: outbox relay publishes payment.initiated (trace continued)
    Q->>P: deliver (manual ack)
    P->>DB: Pending → Processing
    P->>F: CheckPayment (deadline, retry, breaker)
    F-->>P: Approve / Review / Reject + risk score
    P->>PSP: POST /api/charges (Idempotency-Key = payment id)
    PSP-->>P: 202 Accepted (provider reference)
    P->>DB: store provider reference; ack message
    Note over PSP,W: later, NEW trace (linked to the payment's trace)
    PSP->>W: POST /api/webhooks/provider (HMAC signed, maybe twice)
    W->>DB: TX: processed_webhooks + Completed/Failed + history + outbox
    W->>Q: outbox relay publishes payment.completed
    Q->>S: deliver
    S->>DB: settlement_records (unique per payment)
```

Status machine (enforced in `PaymentStateMachine` and the `Payment` aggregate):

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Processing : processing started
    Pending --> Cancelled : DELETE /api/payments/{id}
    Pending --> Completed : webhook overtook processing
    Pending --> Failed
    Processing --> Completed : provider webhook succeeded
    Processing --> Failed : fraud reject / decline / failure webhook / DLQ
    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
```

---

## 3. Project structure

```
PayBridge.sln
├── docker-compose.yml            # whole system: 7 app containers + 7 infra/observability containers
├── Dockerfile                    # one parameterised multi-stage image for every .NET service
├── Directory.Build.props         # net9.0, nullable, implicit usings
├── Directory.Packages.props      # central NuGet versions
├── protos/fraud.proto            # gRPC contract (server + client generated from the same file)
├── deploy/
│   ├── otel-collector/config.yaml        # OTLP in → Jaeger + Prometheus out, PII scrubbing
│   ├── prometheus/{prometheus,alerts}.yml # scrape config + SLO/alert rules
│   └── grafana/                          # provisioned datasources + "PayBridge – Payments Overview"
├── src/
│   ├── BuildingBlocks/
│   │   ├── PayBridge.Domain          # entities, state machine, events, settlement calculator (no deps)
│   │   ├── PayBridge.BuildingBlocks  # OpenTelemetry + Serilog setup, metrics, trace propagation,
│   │   │                             # health endpoints, PII masking, webhook HMAC
│   │   └── PayBridge.Infrastructure  # EF Core DbContext + migrations, outbox writer/relay, payment
│   │                                 # lifecycle, RabbitMQ publisher/consumer base, Redis stores
│   ├── Services/
│   │   ├── PayBridge.PaymentApi        # Api/ (controllers, problem details) + Application/ (use cases)
│   │   ├── PayBridge.ProcessingService # Consumers/, Application/PaymentProcessor, Clients/, Resilience/
│   │   ├── PayBridge.FraudService      # gRPC service + Rules/FraudRulesEngine
│   │   ├── PayBridge.ProviderService   # mock PSP: Api/, Simulation/, Webhooks/ dispatcher
│   │   ├── PayBridge.WebhookReceiver   # Api/ + Application/ (processor, dedupe)
│   │   └── PayBridge.SettlementService # Consumers/ + Application/SettlementWriter
│   └── Tools/PayBridge.Migrator        # migrations + seed, runs once before the services
├── tests/
│   ├── PayBridge.UnitTests         # 105 tests, no external dependencies
│   └── PayBridge.IntegrationTests  # 38 tests on real PostgreSQL/Redis/RabbitMQ (Testcontainers)
├── requests/paybridge.http         # ready-made HTTP requests
└── scripts/demo.ps1                # creates one payment per test token and prints outcomes
```

Layering follows clean-architecture direction: `Domain` has no dependencies; `Infrastructure` implements
persistence/messaging/caching; each service has thin `Api`/`Consumers` adapters over `Application` use cases.
All dependencies are injected via interfaces (`IPaymentService`, `IPaymentProcessor`, `IFraudCheckService`,
`IPaymentProviderClient`, `IIdempotencyStore`, `IMessagePublisher`, …) and all I/O is asynchronous.

---

## 4. Database design

```mermaid
erDiagram
    merchant_configurations ||--o{ payments : "merchant_id (FK, restrict)"
    payments ||--o{ payment_history : "payment_id (FK, cascade)"
    payments ||--o| settlement_records : "payment_id (FK, unique)"
    payments ||..o{ processed_webhooks : "payment_id (indexed)"
    payments ||..o{ outbox_events : "aggregate_id (indexed)"

    merchant_configurations {
        varchar merchant_id PK
        varchar name
        bool is_active
        numeric max_transaction_amount
        text_array supported_currencies
        numeric fee_percent
        numeric fixed_fee
    }
    payments {
        uuid id PK "UUIDv7 (time ordered)"
        varchar merchant_id FK
        numeric amount "CHECK > 0"
        char currency "CHECK ^[A-Z]{3}$"
        varchar status
        varchar customer_reference "opaque id, no PII"
        varchar payment_method_token "provider token, no PAN"
        varchar idempotency_key "UNIQUE(merchant_id, idempotency_key)"
        varchar request_fingerprint "sha256 of request"
        varchar provider_reference "UNIQUE where not null"
        int fraud_risk_score "CHECK 0..100"
        varchar trace_parent "W3C, for trace links"
        xid xmin "optimistic concurrency"
    }
    payment_history {
        bigint id PK "identity"
        uuid payment_id FK
        varchar from_status
        varchar to_status
        varchar reason
        varchar source "service that made the change"
        varchar trace_id
        timestamptz occurred_at
    }
    settlement_records {
        uuid id PK
        uuid payment_id FK "UNIQUE - idempotent consumer"
        numeric gross_amount
        numeric fee_amount
        numeric net_amount "CHECK net = gross - fee"
        date settlement_date "T+1 business day"
        uuid source_event_id
    }
    outbox_events {
        uuid id PK "= event id"
        uuid aggregate_id
        varchar routing_key
        jsonb payload
        varchar trace_parent
        timestamptz processed_at "partial index WHERE NULL"
        int attempts
    }
    processed_webhooks {
        varchar event_id PK "dedupe guarantee"
        uuid payment_id
        varchar payload_hash
        varchar outcome
    }
```

**Migrations:** `src/BuildingBlocks/PayBridge.Infrastructure/Persistence/Migrations` (EF Core, snake_case naming).
The `db-migrator` container applies them and seeds three merchants (`merchant_demo` USD/EUR/GBP,
`merchant_books` EUR only, `merchant_suspended` inactive). Add a migration with:

```bash
dotnet tool restore
dotnet ef migrations add <Name> --project src/BuildingBlocks/PayBridge.Infrastructure --output-dir Persistence/Migrations
```

**Indexes:** `(merchant_id, idempotency_key)` unique; `(status, created_at)` and `(merchant_id, created_at)` for
filtering/paging; partial unique `provider_reference`; `(payment_id, occurred_at)` for history; partial
`outbox_events(occurred_at) WHERE processed_at IS NULL` keeps relay polling O(pending), not O(table).

**Transactions:**
* Create payment = payment + history + `PaymentInitiated` outbox row in one `SaveChanges` (one transaction).
* Webhook = inbox row + status change + history + outbox row in one transaction — the inbox primary key makes duplicates fail the whole transaction.
* Outbox relay claims rows with `SELECT … FOR UPDATE SKIP LOCKED` so several relays never double-claim.
* `xmin` optimistic concurrency protects against the processing service and webhook receiver updating the same payment simultaneously.

---

## 5. API documentation

Interactive docs: **http://localhost:5000/swagger** (Payment API), http://localhost:5003/swagger (Webhook
Receiver), http://localhost:5004/swagger (mock provider). Sample requests: `requests/paybridge.http`.

### Payment Management API (`http://localhost:5000`)

| Method | Path | Description |
|---|---|---|
| `POST` | `/api/payments` | Create a payment. **Header `Idempotency-Key` required** (8–128 chars). `201` new, `200` + `Idempotent-Replayed: true` replay, `400` validation, `409` same key in flight, `422` key reused with different body |
| `GET` | `/api/payments/{id}` | Get a payment |
| `GET` | `/api/payments` | Search: `merchantId, status, customerReference, from, to, minAmount, maxAmount, sortBy (createdAt\|amount\|updatedAt), sortDirection, page, pageSize (≤100)` |
| `DELETE` | `/api/payments/{id}` | Cancel (soft delete; only `Pending`; financial rows are never hard-deleted) |
| `GET` | `/api/payments/{id}/history` | Audit trail with source service and trace id per change |
| `GET/POST` | `/api/merchants` | List / create merchant configuration |
| `GET/PUT` | `/api/merchants/{merchantId}` | Read (Redis cache-aside) / update (invalidates cache) |
| `GET` | `/api/settlements` | Settlement records (`merchantId, settlementDate, page, pageSize`) |
| `GET` | `/api/settlements/summary/{merchantId}` | Totals per day and currency |
| `GET/PUT` | `/api/admin/features/payment-processing` | Read / flip the processing kill-switch at runtime (`{"enabled": false}`) |
| `GET` | `/health/live`, `/health/ready` | Liveness (process) / readiness (PostgreSQL, Redis, RabbitMQ) |

Example:

```bash
curl -X POST http://localhost:5000/api/payments \
  -H "Content-Type: application/json" -H "Idempotency-Key: order-1042-attempt-1" \
  -d '{"merchantId":"merchant_demo","amount":49.99,"currency":"USD","customerReference":"cust_8f2a91","paymentMethodToken":"tok_visa"}'
```

Errors are RFC 7807 problem details and always include `traceId`, so a client error can be looked up in Jaeger.

### Test tokens (drive the mock fraud service and provider)

| `paymentMethodToken` | Result |
|---|---|
| `tok_visa` (or anything else) | Approved → accepted → success webhook → **Completed** → settlement record |
| `tok_decline` | Provider answers 402 → **Failed** (`card_declined`) |
| `tok_insufficient_funds` | Accepted, failure webhook → **Failed** (`insufficient_funds`) |
| `tok_fraud` | Fraud score 95 → **Failed** (fraud rejected), provider never called |
| `tok_flaky` | Provider 503 twice, then OK → shows **HTTP retries with backoff** in the trace |
| `tok_error` | Provider always 503 → retries → **circuit breaker opens** → broker retries → **DLQ** → **Failed** |
| `tok_timeout` | Provider responds after 10 s → per-attempt **timeout** (3 s) → retries |
| `tok_duplicate_webhook` | Webhook delivered twice → second is acknowledged as **Duplicate** |
| `tok_fraud_unavailable` | Fraud service returns gRPC `UNAVAILABLE` → gRPC retries → broker retries → DLQ |

Other fraud signals: amount ≥ 5,000 / ≥ 9,000, customer reference `cust_fraud*`, more than 5
payments per customer per minute (velocity). `merchant_books` only accepts EUR; `merchant_suspended` is inactive.

### Fraud gRPC (`fraud-service:8080`, host `localhost:5012`)

`paybridge.fraud.v1.FraudCheck/CheckPayment(FraudCheckRequest) → FraudCheckReply{decision, risk_score, reasons, model_version}`
— see `protos/fraud.proto`. Example: `grpcurl -plaintext -import-path protos -proto fraud.proto -d '{"payment_id":"1","merchant_id":"m","amount":"10.00","currency":"USD","customer_reference":"c","payment_method_token":"tok_visa"}' localhost:5012 paybridge.fraud.v1.FraudCheck/CheckPayment`

### Webhook Receiver (`http://localhost:5003`)

`POST /api/webhooks/provider` with header `X-Provider-Signature: t=<unix>,v1=<hex HMAC-SHA256(secret, "<t>.<body>")>`
(5-minute replay tolerance). Body: `eventId, eventType, providerReference, merchantReference (payment id), status (succeeded|failed), failureReason, amount, currency, occurredAt`.
Responses: `200 {outcome: Applied|Duplicate|IgnoredTerminal|Mismatch}`, `401` bad signature, `404` unknown payment (provider retries).

---

## 6. Messaging topology

```
paybridge.events (topic) ── payment.initiated ──▶ processing.payment-initiated ──(reject)──▶ paybridge.dlx ──▶ processing.payment-initiated.dlq
                         └─ payment.completed ──▶ settlement.payment-completed ──(reject)──▶ paybridge.dlx ──▶ settlement.payment-completed.dlq
     {queue}.retry  (per-message TTL = exponential backoff, dead-letters back into {queue})
```

* Events: `PaymentInitiated`, `PaymentCompleted`, `PaymentFailed`, `PaymentCancelled` (JSON, persistent, `MessageId` = event id).
* Publishing: transactional outbox → publisher confirms (`BasicPublishAsync` awaits the broker ack).
* Consuming (`RabbitMqConsumerService<T>`): manual ack, prefetch 10–20. On failure the message is re-published to
  `{queue}.retry` with `x-retry-count` and a TTL of 2 s, 4 s, 8 s, … (confirmed **before** the original is acked),
  then flows back. After `MaxRetryAttempts` (5) or on a non-retryable error (malformed JSON, unknown payment,
  provider 4xx) it is **rejected without requeue → DLX → `.dlq`**, after invoking a dead-letter hook (the
  processing service marks the payment `Failed` there unless the provider already holds it).
* Inspect everything in the **RabbitMQ Management UI: http://localhost:15672** (`paybridge` / `paybridge`).

---

## 7. Resilience

| Concern | Implementation |
|---|---|
| Retry + exponential backoff | Polly v8 pipelines for HTTP (`AddResilienceHandler`) and gRPC (`AddResiliencePipeline`): 3 retries, exponential + jitter. Broker-level retries via retry queue (2 s → 60 s cap). Outbox relay retries failed publishes on the next poll. |
| Timeouts | Per-attempt timeout (provider 3 s, fraud 2 s + gRPC deadline) and total timeout (15 s / 10 s) |
| Circuit breaker | Per dependency (`payment-provider`, `fraud-service`): opens at ≥ 50 % failures over 30 s (min 5 calls), 20 s break, half-open probe. State exported as `paybridge_circuit_breaker_state` and as span events. |
| Idempotent payments | `Idempotency-Key` → Redis fast path (`SET NX` lock + cached result, 24 h) → DB unique index as source of truth; request fingerprint detects key reuse with a different body (422); concurrent duplicates → single row. |
| Idempotent provider calls | Processing sends `Idempotency-Key: <paymentId>` so retried POSTs never double-charge; the provider replays the original result. |
| Duplicate webhooks | Redis fast-path check + `processed_webhooks` primary key inside the same transaction as the status change. Late/conflicting webhooks for terminal payments are recorded but not applied. |
| Message ack / retry / DLQ | Manual acks, confirmed retry re-publish, DLX + DLQ per queue, dead-letter hook. |
| Idempotent consumers | Processing is resumable per step (skips terminal / already-submitted payments); settlement has a unique `payment_id`. |
| Runtime kill-switch | `PUT /api/admin/features/payment-processing {"enabled":false}` stores a flag in Redis; the consumer cancels its RabbitMQ subscription within 2 s (payments stay safely queued as `Pending`) and resumes when re-enabled — no restart. Defaults come from `Features:PaymentProcessingEnabled` (reloadable `IOptionsMonitor`). |
| Graceful degradation | Redis outages fall back to PostgreSQL for idempotency, merchant config and flags; services start even if Redis is down. |

---

## 8. Observability

### Distributed tracing

Every service exports traces via OTLP to the Collector, which forwards to Jaeger.

* **Captured:** ASP.NET Core (REST + gRPC server), HttpClient, gRPC client, Npgsql (every SQL statement), Redis
  (StackExchange.Redis), RabbitMQ publish/consume (custom producer/consumer spans with W3C `traceparent` in
  message headers), plus business spans (`fraud check`, `webhook process`) and span events for status changes,
  retries and circuit-breaker transitions.
* **Propagation:** W3C Trace Context over HTTP/gRPC headers and AMQP headers. The outbox stores the `traceparent`
  of the request that wrote the event, so the relay's publish span continues the original trace even though
  it runs later on a background thread.
* **Trace links:** a real PSP calls the webhook from its own context, so each webhook delivery is a **new trace**.
  `payments.trace_parent` is stored at creation; the webhook receiver creates its `webhook process` span with an
  **`ActivityLink` (FOLLOWS_FROM)** to that trace, and the provider links its delivery span to the charge request.
* Every span carries `payment.id`, so in Jaeger you can search **Tags: `payment.id=<id>`** to get all traces of
  one payment (create → process, provider callback → settlement).

**What one payment looks like in Jaeger** (service `payment-api`, operation `POST api/payments`):

```
payment-api        POST api/payments
├─ redis           GET/SET idempotency key, merchant cache
├─ npgsql          INSERT payments / payment_history / outbox_events
└─ payment-api     payment.initiated publish                (outbox relay, same trace)
   └─ processing   processing.payment-initiated process     (RabbitMQ consumer)
      ├─ npgsql    UPDATE payments (Pending → Processing)
      ├─ processing fraud check
      │  └─ grpc   FraudCheck/CheckPayment ─▶ fraud-service
      ├─ http      POST payment-provider /api/charges  (retries visible as events/extra spans)
      └─ npgsql    UPDATE payments (provider reference)

payment-provider   provider webhook deliver   (new trace, linked to the charge)
└─ webhook-receiver POST api/webhooks/provider
   └─ webhook process  ──FOLLOWS_FROM──▶ original payment trace
      └─ webhook-receiver payment.completed publish
         └─ settlement  settlement.payment-completed process → INSERT settlement_records
```

### Custom metrics (Prometheus names)

| Metric | Type | Labels |
|---|---|---|
| `paybridge_payments_requests_total` | counter | `outcome` (created, replayed, rejected, conflict, idempotency_mismatch) |
| `paybridge_payments_succeeded_total` / `paybridge_payments_failed_total` | counter | `reason`, `source` |
| `paybridge_payment_processing_duration_seconds` | histogram | `outcome` |
| `paybridge_payment_lifecycle_duration_seconds` | histogram | `status` (create → terminal) |
| `paybridge_retry_attempts_total` | counter | `dependency` (payment-provider, fraud-service, rabbitmq, outbox-publish) |
| `paybridge_circuit_breaker_state` | gauge | `circuit` (0 closed, 1 open, 2 half-open) |
| `paybridge_messages_published_total`, `paybridge_messages_consumed_total`, `paybridge_messages_dead_lettered_total` | counter | `routing_key` / `queue`, `outcome` |
| `paybridge_message_processing_duration_seconds` | histogram | `queue`, `outcome` |
| `paybridge_outbox_pending` | gauge | – |
| `paybridge_webhooks_received_total`, `paybridge_fraud_decisions_total`, `paybridge_settlements_created_total`, `paybridge_cache_lookups_total` | counter | outcome/decision/currency/result |
| `rabbitmq_queue_messages_ready` | gauge | `queue` (RabbitMQ Prometheus plugin) |
| `http_server_request_duration_seconds`, runtime, Npgsql metrics | built-in | `service_name`, route, … |

Grafana (http://localhost:3000, anonymous admin) opens the provisioned **PayBridge – Payments Overview**
dashboard: request rate, success rate, failures by reason, processing/lifecycle percentiles, retries,
circuit-breaker state, consumer throughput/DLQ, queue depth, webhook outcomes, HTTP p95 per service. Jaeger is
provisioned as a Grafana datasource too. Alert rules for the SLOs are in `deploy/prometheus/alerts.yml`
(visible at http://localhost:9090/alerts).

### Structured logging

Serilog writes compact JSON to stdout (`docker compose logs -f processing-service`) and sends the same events over
OTLP to the Collector, which forwards them to Loki. In Grafana: *Explore* → **Loki** →
`{service_namespace="paybridge"}`; the *View trace* link on a log line opens its Jaeger trace. Every log event carries
`Service`, `TraceId`, `SpanId` and — inside payment scopes — `PaymentId`, so logs and traces join on `TraceId`.
Sensitive data is not logged (see §13), and a masking enricher redacts properties such as `Email`, `CardNumber`,
`Token`, `Authorization` if they ever appear.

```json
{"@t":"2026-12-20T12:07:45.07Z","@m":"Payment 01a29359-b249-… submitted to provider as \"ch_ec1c62266ab3…\"","@tr":"a3c49ada079c7e989359abce8b38ac1d","@sp":"7873c315710b2911","PaymentId":"01a29359-b249-…","ProviderReference":"ch_ec1c62266ab3…","SourceContext":"PayBridge.ProcessingService.Application.PaymentProcessor","MessageId":"5682b251-…","Queue":"processing.payment-initiated","RetryCount":0,"Service":"processing-service","TraceId":"a3c49ada079c7e989359abce8b38ac1d","SpanId":"7873c315710b2911"}
```

### Health checks

`/health/live` (no dependencies – restart signal) and `/health/ready` (PostgreSQL via EF `CanConnect`,
Redis `PING`, RabbitMQ connection) on every service; JSON output with per-check status and latency.

---

## 9. Running with Docker

Prerequisites: Docker Desktop / Docker Engine with Compose v2. Nothing else is needed (the .NET SDK runs inside the build).

```bash
docker compose up --build          # foreground
docker compose up --build -d       # detached; then: docker compose ps
./scripts/demo.ps1                 # optional: one payment per test token (PowerShell)
docker compose down -v             # stop and delete data
```

Start-up order is handled by Compose: infrastructure health checks → `db-migrator` runs to completion →
services start. All containers share the default Compose network and address each other by service name.

| UI / endpoint | URL |
|---|---|
| Payment API Swagger | http://localhost:5000/swagger |
| Webhook Receiver Swagger | http://localhost:5003/swagger |
| Mock Provider Swagger | http://localhost:5004/swagger |
| Jaeger | http://localhost:16686 |
| Grafana | http://localhost:3000 (override with `GRAFANA_PORT=3001 docker compose up`) |
| Prometheus | http://localhost:9090 |
| RabbitMQ Management | http://localhost:15672 (paybridge / paybridge) |
| Collector Prometheus exporter | http://localhost:8889/metrics |
| Health | http://localhost:500{0..5}/health/ready (fraud: 5002) |

**Reviewer walkthrough**

1. `docker compose up --build`, wait until `payment-api` logs appear (≈1–2 min on first build).
2. Swagger → `POST /api/payments` with `Idempotency-Key: demo-0001` and `tok_visa`. Note the returned `id`.
3. `GET /api/payments/{id}` a few seconds later → `Completed`; `GET /api/payments/{id}/history` shows the three
   transitions with the service and trace id of each; `GET /api/settlements` shows the settlement record.
4. Jaeger → service `payment-api` → *Find Traces* (or Tags `payment.id=<id>`) → open `POST api/payments` to see the
   end-to-end trace across payment-api → RabbitMQ → processing → fraud-service (gRPC) → payment-provider (HTTP).
   Search service `webhook-receiver` to see the callback trace and its link back to the original trace.
5. Try `tok_flaky`, `tok_error`, `tok_duplicate_webhook`, and the kill-switch; watch Grafana and the RabbitMQ UI.

---

## 10. Testing

```bash
dotnet test tests/PayBridge.UnitTests          # 105 tests, ~1 s, no dependencies
dotnet test tests/PayBridge.IntegrationTests   # 38 tests, needs Docker (Testcontainers starts PostgreSQL, Redis, RabbitMQ)
dotnet test                                    # everything
```

| Area | Tests |
|---|---|
| Unit – domain | state machine, payment aggregate rules, settlement fees and T+1 calendar |
| Unit – API | business validation (merchant limits, currencies, PII rejection), idempotency-key format, request fingerprint, token masking |
| Unit – resilience | real Polly pipelines: HTTP retries to success, no retry on 4xx, attempt timeout, **circuit opens and fails fast**, gRPC transient retries, gRPC status classification, broker backoff schedule |
| Unit – mocks/security | fraud rules incl. velocity window (fake clock), provider simulator, HMAC signatures (tamper/replay/malformed), log PII masking |
| Integration – API + DB | `WebApplicationFactory` over real PostgreSQL/Redis/RabbitMQ: atomic create (payment + history + outbox), **idempotent replay, 422 on key reuse, 10 concurrent duplicates → 1 row**, validation, filtering/paging, cancel + 409, problem details, merchant cache invalidation, readiness |
| Integration – processing | approve/submit, **redelivery does not double charge**, fraud reject → `PaymentFailed`, decline, **provider outage → retryable → resumes**, terminal skip, dead-letter hook behaviour |
| Integration – webhooks | apply, **duplicate applied once**, **6 concurrent duplicate deliveries → exactly one**, late conflicting webhook ignored, amount mismatch, unknown payment, HTTP signature enforcement + replay |
| Integration – RabbitMQ | ack once, **transient failure → retry queue → success**, **repeated failure → DLQ after N retries**, malformed → DLQ immediately, **settlement consumer idempotent under duplicate events**, outbox relay continues stored trace, outbox failure bookkeeping |
| Integration – DB | unique idempotency index, check constraint, FK, optimistic concurrency (`xmin`) |

---

## 11. Service Level Objectives

Measured from the metrics above (28-day rolling window unless stated). Error budgets drive alerting in
`deploy/prometheus/alerts.yml`.

| # | SLO | SLI (PromQL sketch) | Target |
|---|---|---|---|
| 1 | **Payment acceptance latency** – `POST /api/payments` answers quickly | `histogram_quantile(0.95, rate(http_server_request_duration_seconds_bucket{service_name="payment-api",http_route="api/payments",http_request_method="POST"}[5m]))` | p95 < 300 ms, p99 < 1 s |
| 2 | **Technical success rate** – payments do not fail for *our* reasons (declines and fraud rejections are correct outcomes, not errors) | `1 - rate(paybridge_payments_failed_total{reason="processing_error"}) / rate(paybridge_payments_requests_total{outcome="created"})` | ≥ 99.9 % (budget ≈ 43 min/month equivalent) |
| 3 | **Time to final status** – a created payment reaches a terminal state quickly | `histogram_quantile(0.95, rate(paybridge_payment_lifecycle_duration_seconds_bucket[5m]))` | p95 < 10 s, p99 < 60 s |
| 4 | **Event delivery freshness** – lifecycle events reach RabbitMQ promptly | `max(paybridge_outbox_pending)` and DLQ depth | outbox backlog < 100 for 99 % of minutes; DLQ empty within 1 h |
| 5 | **API availability** | `1 - rate(http 5xx) / rate(http total)` for payment-api | ≥ 99.95 % |

---

## 12. Incident runbook: payment provider outage

**Symptoms / alerts:** `CircuitBreakerOpen{circuit="payment-provider"}`, rising `paybridge_retry_attempts_total{dependency="payment-provider"}`,
payments stuck in `Processing` without provider reference, growing `processing.payment-initiated` retry/DLQ
queues, SLO 3 burning.

1. **Confirm scope (2 min).** Grafana → *Circuit breaker state* and *Retry attempts by dependency*. Jaeger →
   service `processing-service`, tag `error=true`: provider spans show `503`/timeouts and `circuit_breaker.open`
   events. `curl http://localhost:5004/health/ready` (provider) and check status page of the real PSP.
2. **Stop the bleeding (1 min).** Pause processing so new payments are *queued, not failed*:
   `PUT /api/admin/features/payment-processing {"enabled": false}`. The API keeps accepting payments (`Pending`);
   messages accumulate in `processing.payment-initiated` (RabbitMQ UI) — nothing is lost.
3. **Communicate.** Post incident status; payments are delayed, not lost; no double charges are possible
   (provider idempotency key = payment id).
4. **Fix / wait for the provider.** If it is our side (DNS, credentials, network policy), fix and redeploy.
   Verify with a single `tok_visa` payment once processing is re-enabled.
5. **Recover.** `PUT … {"enabled": true}`. Watch queue depth drain, circuit go `half-open → closed`, success
   rate recover. Prefetch × replicas bound the burst sent to the provider; scale `processing-service` replicas
   only after the provider is stable.
6. **Clean up the DLQ.** Messages dead-lettered *during* the outage already marked their payments `Failed`
   (reason `Processing failed permanently: …`) if no provider reference existed. Decide with the business whether
   to ask customers to retry (new idempotency key) or to replay: shovel `processing.payment-initiated.dlq` back to
   the main queue only for payments still `Pending/Processing`. Payments with a provider reference are left
   to the webhook — check `processed_webhooks` with `outcome=IgnoredTerminal/Mismatch` for any that need
   **manual reconciliation** (provider says succeeded but we marked failed → refund or re-open).
7. **Post-incident.** Timeline from Jaeger/Grafana, error budget impact on SLO 2/3, tune breaker thresholds/timeouts.

---

## 13. PII and data governance

* **Data minimisation by design:** the API never accepts card data — only provider tokens (`tok_…`); requests
  containing PAN-like digit runs or e-mail addresses in `customerReference` are rejected.
  Customers are identified by an opaque `customerReference`; no names, e-mails, phone numbers or addresses are stored.
* **Responses** mask the payment method (`tok_****isa`).
* **Logs:** only ids, amounts, statuses and reasons are logged. Request/response bodies and headers are never
  logged. A Serilog enricher redacts well-known sensitive property names (`Email`, `CardNumber`, `Cvv`, `Token`,
  `Authorization`, `Iban`, …) as defence in depth (covered by unit tests).
* **Traces:** span attributes are business ids only. `SetVerboseDatabaseStatements` is off for Redis; the
  Collector's `attributes/redact` processor deletes authorization/cookie headers, `user.email` and DB parameters
  and hashes `enduser.id` before anything reaches storage — central enforcement independent of service code.
* **Webhook security:** HMAC-SHA256 signatures with timestamp (replay window 5 min), constant-time comparison;
  only the SHA-256 hash of webhook payloads is stored.
* **Retention:** payments/history/settlements are financial records (retain per regulation, e.g. 7–10 years; never
  hard-deleted — cancellation is a status). `processed_webhooks` and `outbox_events` are operational and can be
  purged after 30–90 days. Redis keys expire (idempotency 24 h, merchant cache 5 min, webhook dedupe 72 h).
  Recommended telemetry retention: traces 7 days, logs 30 days, metrics 13 months (downsampled).
* **Access:** in production, admin endpoints need authN/Z (e.g. OAuth2 scopes), secrets come from a vault (not
  compose env vars), TLS/mTLS between services, and least-privilege DB roles per service.
* **Right to erasure:** because only opaque references are stored, erasure is handled in the merchant's customer
  system; PayBridge records stay pseudonymous.

---

## 14. Observability cost at 1,000 payments/minute

Measured on the running stack for one successful payment: **≈ 50 spans** across 3 traces (create/process ≈ 22,
webhook ≈ 18, settlement ≈ 10 — about half are SQL/Redis spans) and **≈ 20 log lines** (including request logs).

| Signal | Volume at 1,000 payments/min (≈ 16.7/s) | Raw size/day | With recommended controls |
|---|---|---|---|
| Spans | 50k/min ≈ 830/s ≈ **72 M/day** | ~0.5–1 KB/span → **35–70 GB/day** | Tail sampling (keep 100 % errors/slow > 2 s, 5–10 % of healthy) + drop DB/Redis child spans of healthy traces → **3–7 GB/day** |
| Logs | 20k/min ≈ **29 M lines/day** | ~400 B → **≈ 12 GB/day** | Health/request logs at Debug, sample success "Information" logs → **4–6 GB/day** |
| Metrics | independent of throughput; ≈ 30 instruments × bounded labels × 7 services ≈ **3–5 k active series** | ~1–2 GB/month at 15 s scrape | Keep labels bounded (never `payment.id`/`merchant.id` on metrics) |

Cost levers and why the design supports them:

* **Sampling:** services use `ParentBased(TraceIdRatio)` (`OpenTelemetry__SamplingRatio`) so a whole trace is kept
  or dropped consistently; tail-based sampling belongs in the Collector (add `tail_sampling` with policies for
  `status_code=ERROR`, latency, and `payment.id` probabilistic) so failures are never sampled away.
* **Metrics for aggregates, traces for examples:** SLOs, alerts and dashboards use metrics (cheap, 100 % accurate);
  traces are for drill-down, so aggressive trace sampling does not hurt SLO accuracy.
* **Cardinality discipline:** high-cardinality ids live on spans and logs only.
* **Batching/compression:** OTLP gRPC with batch processor; one Collector per node in production (agent) plus a
  gateway tier for tail sampling.
* Rough managed-backend cost at list prices of typical SaaS vendors (≈ $0.10–0.30/GB ingest + retention):
  **~$400–1,500/month** with controls vs **~$5–15k/month** sending everything unsampled — the main driver is
  span volume, so sampling is the first lever.

---

## 15. Design decisions and trade-offs

| Decision | Why | Trade-off |
|---|---|---|
| **Shared PostgreSQL database**, one `DbContext` in `Infrastructure`, separate migrator | Strong consistency for the payment aggregate across processing/webhook/settlement, simple local setup, one migration history; single writer for schema | Services are coupled at the schema level. Production path: database-per-service (payments owned by the API; processing/webhook would call it or own their projections). The outbox and the `IPaymentLifecycle` abstraction keep this migration contained. |
| **Transactional outbox** + relay in each writer service with `SKIP LOCKED` | No dual-write problem: an event exists iff the state change committed | At-least-once delivery and up to ~500 ms extra latency (polling). Consumers must be idempotent (they are). CDC (Debezium) would remove polling at the cost of more infrastructure. |
| **Asynchronous provider result via webhook** | Matches real PSPs; lets us demonstrate trace links and duplicate handling | Payments sit in `Processing` until the callback; needs reconciliation for lost webhooks (a provider polling job is the natural next step). |
| **Broker retries via TTL retry queue + DLX** instead of in-process sleeping | Frees consumer capacity, survives restarts, visible in RabbitMQ UI | Per-message TTL only expires at the queue head, so mixed delays can wait behind a longer one; the delayed-message plugin or one retry queue per tier would fix that. |
| **Two resilience layers** (Polly per call + broker retries per message) | Fast retries for blips, slow retries for outages, circuit breaker to protect the provider | Retries multiply (3 × 5 attempts worst case); bounded by idempotency keys and the breaker. |
| **Redis as fast path, DB as source of truth** for idempotency/dedupe | Low latency and no hard dependency on Redis | Two sources to reason about; correctness never depends on Redis. |
| **Kill-switch in Redis** polled by the consumer | Instant, cluster-wide, no restart, messages preserved | Up to 2 s reaction delay; a dedicated feature-flag service would add auditing/targeting. |
| **Manual RabbitMQ spans** instead of the client's built-in instrumentation | Full control over span names, semantic attributes, links and outbox trace continuation | A little more code than enabling a library. |
| **Mocks are realistic but in-memory** (provider charge store, fraud velocity) | Keeps the focus on the main services | State resets on restart. |
| **UUIDv7 payment ids** | Time-ordered ids keep B-tree inserts local and make ids sortable | Leaks creation time (acceptable). |
| **No authentication** | Out of scope for the exercise (Swagger-driven review) | Must be added before any real deployment (see §13). |

---

## 16. AI tools used

This project was built with **Claude Code (Anthropic)** as an AI pair-programmer: it scaffolded the solution,
wrote the services, tests, Docker/observability configuration and this README, and verified the result by
building the solution, running the unit and Testcontainers integration test suites, and exercising the running
Compose stack (payments per test token, kill-switch, circuit breaker/DLQ, Jaeger traces, Prometheus metrics).
All code should be reviewed like any other contribution before production use.
