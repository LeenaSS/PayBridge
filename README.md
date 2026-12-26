# PayBridge – Observable Payment Processing System

PayBridge is a payment processing system developed using **C#, ASP.NET Core 9, PostgreSQL, Entity Framework Core, Redis, RabbitMQ, gRPC, and OpenTelemetry**.

The project demonstrates how a payment request can be accepted, validated, stored in a database, and processed asynchronously using messaging.

It focuses on:

- Clean Architecture and separation of responsibilities.
- Payment creation and business validation.
- PostgreSQL persistence using Entity Framework Core.
- Redis caching and idempotency.
- RabbitMQ for asynchronous communication.
- Transactional Outbox pattern for reliable event publishing.
- Payment status tracking and history.
- Webhook handling for payment status updates.
- Settlement record persistence.
- OpenTelemetry for distributed tracing, metrics and logs.
- Structured logging and health checks.

The solution uses separate services communicating over a network. Some external integrations, such as fraud detection and the payment provider, use mock implementations to demonstrate the communication flow.

---

## Contents

1. Architecture Overview
2. Payment Lifecycle
3. Project Structure
4. Database Design
5. API Documentation
6. Messaging and RabbitMQ
7. Resilience and Reliability
8. Observability
9. Running the Application
10. Testing
11. Service Level Objectives
12. Incident Runbook
13. PII and Data Governance
14. Observability Cost Considerations
15. Design Decisions and Trade-offs
16. AI Tools Used

---

## 1. Architecture Overview

PayBridge follows a layered architecture with separate services for payment management, payment processing, webhook handling, and settlement processing.

### Architecture Diagram

```mermaid
flowchart LR
    Client[Client / Swagger / Postman]

    subgraph Services
        API[Payment Management API]
        Processing[Payment Processing Service]
        Fraud[Fraud Detection - Mock]
        Provider[Payment Provider - Mock]
        Webhook[Webhook Receiver]
        Settlement[Settlement Consumer]
    end

    subgraph Infrastructure
        DB[(PostgreSQL)]
        Redis[(Redis)]
        RabbitMQ{{RabbitMQ}}
    end

    subgraph Observability
        OTEL[OpenTelemetry Collector]
        Jaeger[Jaeger]
        Prometheus[Prometheus]
        Loki[Loki]
        Grafana[Grafana]
    end

    Client -->|REST| API

    API -->|Validation and Use Cases| API
    API -->|Save Payment + History + Outbox| DB
    API -->|Idempotency / Cache| Redis

    DB -->|Outbox Relay| RabbitMQ
    RabbitMQ --> Processing

    Processing -->|gRPC| Fraud
    Processing -->|HTTP| Provider
    Processing --> DB

    Provider -->|Webhook| Webhook
    Webhook --> DB
    Webhook --> RabbitMQ

    RabbitMQ --> Settlement
    Settlement --> DB

    API -.-> OTEL
    Processing -.-> OTEL
    Webhook -.-> OTEL
    Settlement -.-> OTEL

    OTEL --> Jaeger
    OTEL --> Prometheus
    OTEL --> Loki
    Prometheus --> Grafana
    Loki --> Grafana
    Jaeger --> Grafana
```

### Technology Stack

| Technology | Purpose |
|---|---|
| C# / .NET 9 | Backend development |
| ASP.NET Core Web API | REST API development |
| Entity Framework Core | Database operations |
| PostgreSQL | Relational database |
| Redis | Caching and idempotency |
| RabbitMQ | Asynchronous messaging |
| gRPC | Internal service communication |
| HTTP Client | External provider communication |
| OpenTelemetry | Tracing, metrics and log export |
| Jaeger | Distributed trace visualization |
| Prometheus | Metrics collection |
| Loki | Log storage |
| Grafana | Monitoring dashboards and log search |
| Docker Compose | Containerization |
| xUnit | Unit and integration testing |

### Communication Styles

| Communication | Usage |
|---|---|
| REST | Client to Payment API |
| RabbitMQ | Asynchronous payment events |
| gRPC | Processing service to Fraud service |
| HTTP | Processing service to Payment Provider |
| Webhooks | Provider to Webhook Receiver |
| SQL | Database persistence |

### Layer Responsibilities

**Domain Layer**
- Contains payment entities and business rules.
- Manages payment status transitions.
- Contains domain-level validations.
- Does not depend on Infrastructure.

**Application Layer**
- Handles application use cases.
- Performs request and business validation.
- Coordinates caching, payment status changes and merchant configuration through interfaces.
- Uses the EF Core `DbContext` directly for database access. There is no separate repository layer, because `DbContext` already provides the repository and unit-of-work behaviour.
- Lives in an `Application/` folder inside each service that needs it, not in a shared project.

**Infrastructure Layer**
- Implements database operations using EF Core.
- Handles RabbitMQ publishing and consuming.
- Implements Redis caching.
- Provides the EF Core `DbContext`, entity configurations and migrations.
- Implements the transactional outbox.

The gRPC client for the Fraud service and the HTTP client for the Payment Provider are in the Processing service (`Clients/`).

**API Layer**
- Exposes REST endpoints.
- Accepts client requests.
- Passes requests to the Application layer.
- Returns appropriate HTTP responses.

---

## 2. Payment Lifecycle

The payment lifecycle explains how a payment moves through the application.

### Payment Processing Flow

```mermaid
sequenceDiagram
    participant Client
    participant API as Payment API
    participant App as Application
    participant DB as PostgreSQL
    participant Redis
    participant MQ as RabbitMQ
    participant Processing
    participant Provider
    participant Webhook
    participant Settlement

    Client->>API: POST /api/payments
    API->>App: Create Payment
    App->>Redis: Check Idempotency Key
    App->>DB: Save Payment + History + Outbox
    API-->>Client: 201 Created (Pending)

    DB->>MQ: Outbox Relay Publishes Event
    MQ->>Processing: PaymentInitiated

    Processing->>Processing: Process Payment
    Processing->>Provider: HTTP Charge Request
    Provider-->>Processing: Charge Accepted

    Provider->>Webhook: Payment Status Callback
    Webhook->>DB: Update Payment Status
    Webhook->>DB: Save History + Outbox

    DB->>MQ: Publish PaymentCompleted / PaymentFailed
    MQ->>Settlement: Deliver Event
    Settlement->>DB: Save Settlement Record
```

### Payment Statuses

| Status | Description |
|---|---|
| Pending | Payment request accepted |
| Processing | Payment processing started |
| Completed | Provider confirms successful payment |
| Failed | Payment processing or provider payment failed |
| Cancelled | Payment cancelled before processing |

**Important:** Creating a payment does not mean the payment is successful.

The API initially creates the payment with Pending status. The final status depends on the actual processing result and provider callback.

---

## 3. Project Structure

```text
PayBridge.sln
│
├── docker-compose.yml
├── Dockerfile
│
├── src/
│   │
│   ├── BuildingBlocks/
│   │   ├── PayBridge.Domain/
│   │   ├── PayBridge.Infrastructure/
│   │   └── PayBridge.BuildingBlocks/
│   │
│   ├── Services/
│   │   ├── PayBridge.PaymentApi/
│   │   │   ├── Api/
│   │   │   ├── Application/
│   │   │   └── Program.cs
│   │   │
│   │   ├── PayBridge.ProcessingService/
│   │   │   ├── Consumers/
│   │   │   ├── Application/
│   │   │   ├── Clients/
│   │   │   ├── Resilience/
│   │   │   └── Program.cs
│   │   │
│   │   ├── PayBridge.FraudService/
│   │   │
│   │   ├── PayBridge.ProviderService/
│   │   │
│   │   ├── PayBridge.WebhookReceiver/
│   │   │
│   │   └── PayBridge.SettlementService/
│   │
│   └── Tools/
│       └── PayBridge.Migrator/
│
├── protos/
│   └── fraud.proto
│
├── deploy/
│   ├── otel-collector/
│   ├── prometheus/
│   └── grafana/
│
├── tests/
│   ├── PayBridge.UnitTests/
│   └── PayBridge.IntegrationTests/
│
├── requests/
│   └── paybridge.http
│
└── scripts/
    └── demo.ps1
```

The project follows separation of concerns.

Each layer has a specific responsibility, and dependencies are managed through Dependency Injection.

---

## 4. Database Design

PostgreSQL is used as the primary relational database.

Entity Framework Core handles database operations and migrations.

### Main Tables

| Table | Responsibility |
|---|---|
| payments | Stores payment details and current status |
| payment_history | Maintains payment status history |
| merchant_configurations | Stores merchant configuration |
| outbox_events | Stores events waiting to be published |
| processed_webhooks | Tracks processed webhook events |
| settlement_records | Stores settlement information |

### Database Relationships

```mermaid
erDiagram
    payments ||--o{ payment_history : has
    payments ||--o{ outbox_events : generates
    payments ||--o| settlement_records : creates
    merchant_configurations ||--o{ payments : owns
    payments ||--o{ processed_webhooks : receives

    payments {
        uuid id PK
        varchar merchant_id
        decimal amount
        varchar currency
        varchar status
        varchar idempotency_key
    }

    payment_history {
        bigint id PK
        uuid payment_id FK
        varchar from_status
        varchar to_status
        varchar reason
    }

    outbox_events {
        uuid id PK
        uuid aggregate_id
        varchar routing_key
        jsonb payload
        timestamp processed_at
    }

    settlement_records {
        uuid id PK
        uuid payment_id FK
        decimal gross_amount
        decimal fee_amount
        decimal net_amount
    }
```

### Transactional Outbox Pattern

The Outbox pattern helps maintain consistency between database operations and message publishing.

When a payment is created:

1. Payment details are saved in PostgreSQL.
2. Payment history is saved.
3. An Outbox event is saved in the same database transaction.
4. A background process reads pending Outbox events.
5. The event is published to RabbitMQ.
6. After successful publishing, the Outbox record is marked as processed.

This avoids the problem of saving payment information successfully but failing to publish the corresponding event.

---

## 5. API Documentation

Swagger is used to explore and test the REST APIs.

### Payment Management API

Base URL:

`http://localhost:5000`

| Method | Endpoint | Description |
|---|---|---|
| POST | `/api/payments` | Create a payment |
| GET | `/api/payments/{id}` | Get payment details |
| GET | `/api/payments` | Get payment list |
| DELETE | `/api/payments/{id}` | Cancel a pending payment |
| GET | `/api/payments/{id}/history` | Get payment history |
| GET | `/api/merchants` | Get merchant list |
| POST | `/api/merchants` | Create merchant |
| GET | `/api/settlements` | Get settlement records |
| GET | `/api/admin/features/payment-processing` | Check whether payment processing is enabled |
| PUT | `/api/admin/features/payment-processing` | Enable or disable payment processing (kill switch) |
| GET | `/health/live` | Check application liveness |
| GET | `/health/ready` | Check application readiness |

### Create Payment

Request:

```http
POST /api/payments
Content-Type: application/json
Idempotency-Key: order-1042-attempt-1
```

```json
{
  "merchantId": "merchant_demo",
  "amount": 49.99,
  "currency": "USD",
  "customerReference": "cust_123",
  "paymentMethodToken": "tok_visa"
}
```

The application validates the request and creates a payment with Pending status.

### Idempotency

An idempotency key prevents duplicate payment creation when the same request is submitted multiple times.

For example:

- First request: Payment created.
- Second request with the same key and same request data: Existing result returned.
- Same key with different request data: Request rejected.

Redis provides a fast lookup, while the database unique constraint provides durable protection.

### Kill Switch

An operator can stop payment processing without restarting any service:

```http
PUT /api/admin/features/payment-processing
Content-Type: application/json
```

```json
{
  "enabled": false
}
```

The API continues to accept payments with Pending status, and their messages wait in RabbitMQ. Send `"enabled": true` to resume processing.

---

## 6. Messaging and RabbitMQ

RabbitMQ is used for asynchronous communication between services.

The Payment API does not need to wait for all downstream processing operations to finish before responding to the client.

### Messaging Flow

```text
Payment API
    |
    v
PostgreSQL
    |
    v
Outbox Event
    |
    v
RabbitMQ
    |
    v
Processing Service
    |
    v
Provider / Fraud Integration
    |
    v
Webhook Receiver
    |
    v
RabbitMQ
    |
    v
Settlement Consumer
    |
    v
PostgreSQL
```

### Main Events

| Event | Purpose |
|---|---|
| PaymentInitiated | Starts payment processing |
| PaymentCompleted | Indicates successful payment |
| PaymentFailed | Indicates unsuccessful payment |
| PaymentCancelled | Indicates payment cancellation |

### Why RabbitMQ?

- Decouples services.
- Supports asynchronous processing.
- Allows consumers to process messages independently.
- Helps handle temporary downstream failures.
- Supports message acknowledgements and retries.

---

## 7. Resilience and Reliability

The application considers failure scenarios involving external services and infrastructure.

| Feature | Purpose |
|---|---|
| Idempotency | Prevents duplicate payment creation |
| Transactional Outbox | Prevents losing events during database/message publishing operations |
| Retry | Handles temporary failures |
| Timeout | Prevents operations from waiting indefinitely |
| Circuit Breaker | Prevents repeated calls to an unhealthy dependency |
| Dead Letter Queue | Stores messages that cannot be processed successfully |
| Webhook Deduplication | Prevents duplicate webhook processing |
| Health Checks | Monitors application and dependency health |
| Kill Switch | Allows payment processing to be disabled without restarting the application |

Resilience mechanisms should be monitored through logs, traces and metrics.

---

## 8. Observability

Observability is one of the main requirements of this assessment.

OpenTelemetry is used to collect telemetry from the application.

The three main observability signals are:

### 8.1 Distributed Tracing

Distributed tracing helps follow one payment request across multiple services.

For example:

```text
Client Request
    |
    v
Payment API
    |
    v
PostgreSQL
    |
    v
RabbitMQ
    |
    v
Processing Service
    |
    v
Fraud Service (gRPC)
    |
    v
Payment Provider (HTTP)
    |
    v
Webhook Receiver
    |
    v
Settlement Consumer
    |
    v
PostgreSQL
```

Each operation generates trace information.

Jaeger is used to visualize these traces.

A developer can investigate:

- Which service processed the request?
- How much time did each operation take?
- Which database query was slow?
- Did the HTTP provider request fail?
- Did RabbitMQ message processing take longer?
- Where did an exception occur?

Trace context is propagated across supported communication protocols.

For asynchronous processing, trace context is included in RabbitMQ message headers.

The webhook callback may create a separate trace, which can be linked to the original payment trace.

### 8.2 Custom Metrics

Metrics provide numerical information about application performance.

Prometheus collects metrics, and Grafana displays them in dashboards.

The following metrics are useful for PayBridge.

| Metric | Type | Purpose |
|---|---|---|
| Payment Requests | Counter | Total payment creation requests |
| Successful Payments | Counter | Number of successful payments |
| Failed Payments | Counter | Number of failed payments |
| Payment Processing Duration | Histogram | Time taken to process payments |
| API Request Duration | Histogram | API response time |
| Retry Attempts | Counter | Number of retry attempts |
| Circuit Breaker State | Gauge | Current circuit breaker status |
| Messages Published | Counter | Number of messages published |
| Messages Consumed | Counter | Number of messages consumed |
| Messages Dead Lettered | Counter | Number of failed messages sent to DLQ |
| Pending Outbox Events | Gauge | Number of unpublished events |
| RabbitMQ Queue Depth | Gauge | Number of messages waiting |
| Cache Lookups | Counter | Redis cache hits and misses |

#### Understanding Metrics

**Example 1: Payment Success Rate**

If 1,000 payments are created and 950 are successful:

```text
Total Payments     = 1000
Successful         = 950
Failed             = 50

Success Rate       = 95%
```

This helps understand payment processing performance.

**Example 2: API Response Time**

If the API receives a request and takes 500 milliseconds to respond, the response duration metric records that time.

You can use p95 and p99 percentiles to understand slower requests.

**Example 3: RabbitMQ Queue Depth**

If 1,000 messages are published but only 700 are consumed, 300 messages are waiting.

A continuously increasing queue depth can indicate that consumers are not processing messages fast enough.

**Example 4: Circuit Breaker**

The circuit breaker metric indicates:

- `0` – Closed: Requests are allowed.
- `1` – Open: Requests are temporarily blocked.
- `2` – Half-open: A test request is allowed.

#### Metric Label Cardinality

Metrics should use bounded labels such as:

- Service name
- Outcome
- Dependency
- Queue name
- Payment status

Do not use unique payment IDs, customer IDs or request IDs as metric labels because they create excessive time series.

Use traces and structured logs for individual payment investigation.

### 8.3 Structured Logging

Structured logging helps investigate application issues.

Logs should contain:

- Timestamp
- Service name
- Log level
- Trace ID
- Span ID
- Payment ID where appropriate
- Operation name
- Error details

Example:

```json
{
  "Timestamp": "2026-12-24T10:00:00Z",
  "Level": "Information",
  "Service": "processing-service",
  "Message": "Payment processing started",
  "PaymentId": "payment-123",
  "TraceId": "trace-123",
  "SpanId": "span-123"
}
```

Serilog writes the logs as JSON to the console and also sends them to the OpenTelemetry Collector, which forwards them to Loki:

```text
Services → OpenTelemetry Collector → Loki → Grafana
```

To view the logs, open Grafana → **Explore**, select **Loki** and run a query:

| Logs to view | Query |
|---|---|
| All services | `{service_namespace="paybridge"}` |
| One service | `{service_name="payment-api"}` |

Logs and traces can be correlated using Trace ID.

Sensitive payment information should not be written into logs.

### Observability Tools

| Tool | Responsibility |
|---|---|
| OpenTelemetry | Collects application telemetry |
| OpenTelemetry Collector | Receives and forwards telemetry |
| Jaeger | Distributed tracing |
| Prometheus | Metrics collection |
| Loki | Log storage |
| Grafana | Dashboard visualization and log search |
| Serilog | Structured application logging |

---

## 9. Running the Application

### Prerequisites

- Docker Desktop
- Docker Compose V2

The application services and infrastructure run through Docker Compose.

### Start the Application

```bash
docker compose up --build
```

Run in detached mode:

```bash
docker compose up --build -d
```

Check running containers:

```bash
docker compose ps
```

Stop the application:

```bash
docker compose down
```

### Application URLs

| Application | URL |
|---|---|
| Payment API Swagger | http://localhost:5000/swagger |
| Webhook Receiver Swagger | http://localhost:5003/swagger |
| Payment Provider Swagger | http://localhost:5004/swagger |
| Jaeger | http://localhost:16686 |
| Grafana | http://localhost:3000 (or the port set in `GRAFANA_PORT`) |
| Prometheus | http://localhost:9090 |
| RabbitMQ Management | http://localhost:15672 (login: `paybridge` / `paybridge`) |

If port 3000 is already in use, start Grafana on another port and open http://localhost:3001 instead:

```powershell
$env:GRAFANA_PORT = "3001"; docker compose up --build -d
```

### Payment Testing Flow

1. Start the application using Docker Compose.
2. Open Payment API Swagger.
3. Execute the Create Payment endpoint.
4. Check the payment response.
5. Verify the payment record in PostgreSQL.
6. Check the Outbox event.
7. Observe RabbitMQ message processing.
8. Check the payment status and history.
9. Open Jaeger to inspect the distributed trace.
10. Open Grafana to inspect application metrics and logs.

---

## 10. Testing

xUnit is used as the testing framework for .NET.

### Testing Areas

| Testing Type | Purpose |
|---|---|
| Unit Testing | Tests individual methods and business rules |
| Integration Testing | Tests interactions between application components |
| API Testing | Tests REST endpoints and responses |
| Database Testing | Tests persistence and database operations |
| Messaging Testing | Tests RabbitMQ publishing and consuming |

### Execute Tests

```bash
dotnet test
```

Run a specific test project:

```bash
dotnet test tests/PayBridge.UnitTests
```

Integration tests may require Docker and the relevant infrastructure services.

---

## 11. Service Level Objectives (SLOs)

Service Level Objectives define measurable performance and reliability targets.

The following are proposed targets for the application.

| SLO | Measurement | Target |
|---|---|---|
| API Response Time | Payment API p95 latency | Less than 300 ms |
| API Availability | Successful API requests | At least 99.95% |
| Payment Processing | Time to reach final status, p95 | Less than 10 seconds |
| Event Processing | Pending event backlog | Less than 100 events |

These targets are design objectives, not claims of measured production performance.

### Monitoring

Grafana dashboards and Prometheus alert rules can be used to monitor whether these targets are being met.

---

## 12. Incident Runbook – Payment Provider Failure

### Scenario

The payment provider becomes unavailable or starts returning errors.

### Symptoms

- Increased payment processing failures.
- Increased retry attempts.
- Circuit breaker opens.
- RabbitMQ messages accumulate.
- Payments remain in Processing or Pending.

### Investigation Steps

1. Check Grafana for provider error rates and retry attempts.
2. Open Jaeger and inspect failed provider HTTP spans.
3. Check the circuit breaker state.
4. Inspect RabbitMQ queue depth.
5. Check application logs for exceptions and timeouts.

### Mitigation

1. Disable payment processing through the kill switch if necessary.
2. Keep payment events safely queued.
3. Investigate provider availability.
4. Restore provider connectivity.
5. Re-enable processing.
6. Monitor queue consumption and payment outcomes.
7. Investigate any messages in the Dead Letter Queue.

The objective is to avoid losing payment requests or accidentally charging customers multiple times.

---

## 13. PII and Data Governance

Payment applications handle sensitive information, so data protection is important.

### Data Minimization

- Do not store raw card details.
- Use payment provider tokens.
- Avoid storing unnecessary customer information.
- Use opaque customer references.

### Logging

Do not log:

- Card numbers
- CVV
- Authentication tokens
- Passwords
- Authorization headers
- Sensitive customer information

### Tracing

Avoid placing sensitive request and response information in trace attributes.

Use payment IDs and operation details for correlation.

### Metrics

Do not use customer IDs or payment IDs as metric labels.

Use bounded labels to control metric cardinality.

### Data Retention

Retention periods should be defined based on applicable financial regulations and operational requirements.

---

## 14. Observability Cost Considerations

At 1,000 payments per minute, observability data can grow quickly.

Important considerations include:

- Use sampling for successful traces.
- Retain error and slow traces for investigation.
- Avoid excessive logging.
- Keep metric labels bounded.
- Use batch processing for telemetry export.
- Configure suitable retention periods.
- Avoid collecting unnecessary SQL and Redis details.

Metrics are useful for monitoring overall application performance, while traces help investigate individual requests.

---

## 15. Design Decisions and Trade-offs

| Design Decision | Reason |
|---|---|
| Layered Architecture | Separates business logic from external dependencies |
| PostgreSQL | Provides relational and transactional persistence |
| EF Core | Simplifies database access and migrations |
| Redis | Provides fast caching and idempotency lookup |
| RabbitMQ | Supports asynchronous processing |
| Transactional Outbox | Improves reliability of event publishing |
| Webhooks | Handles asynchronous provider status updates |
| OpenTelemetry | Provides standardized observability |
| Docker Compose | Simplifies application setup and execution |

### Important Trade-offs

- Asynchronous processing improves responsiveness but introduces eventual consistency.
- RabbitMQ requires consumers to handle duplicate message delivery safely.
- Redis improves lookup performance, but the database remains the durable source of truth for payment records.
- Mock services simplify development but do not replace real external provider integrations.
- Distributed tracing provides visibility across services but introduces telemetry storage and processing costs.

---

## 16. AI Tools Used

Claude Code (Anthropic) was used as an AI pair-programming tool during development.

It assisted with:

- Project structure and scaffolding.
- Code implementation.
- Docker and configuration setup.
- Test development.
- README documentation.

All generated code and configurations should be reviewed and validated before production use.

---

**Project Goal**

The main objective of PayBridge is to demonstrate how a .NET payment processing application can be designed using layered architecture, asynchronous messaging, reliable database operations, and observability practices.

The assessment focuses not only on implementing payment functionality but also on understanding how to monitor, debug, and maintain a distributed application.
