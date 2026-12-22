# OLGA Connect NLP API

.NET 10 API for intent normalization, versioned embeddings, eligibility-aware candidate retrieval, reciprocal ranking, deterministic explanations, feedback, and model evaluation.

## Service boundary

OLGA uses two logical APIs that may share one Azure deployment and Azure Database for PostgreSQL Flexible Server during the MVP. Schema and API ownership remain separate.

The Core Product API owns authentication integration, members, profiles, profile visibility, consent, events, event registration, Live Mode, presence, connections, blocks, chat, files, notifications, privacy workflows, moderation, and administration.

The NLP API owns:

- `nlp.NlpIntent` normalization metadata and lifecycle;
- `nlp.NlpEmbedding`, model versions, ranking versions, and processing jobs;
- idempotent match requests, ranked results, explanations, feedback, suppression, and evaluation;
- bounded candidate retrieval through approved read-only projections.

The NLP API must not update Core Product API tables or infer permission from a score. Production eligibility is read from `nlp.vw_member_context_eligibility` and `nlp.vw_member_relationship`, which the database implementation derives from authoritative IAM, profile, consent, event, Live Mode, connection, and block state. Local InMemory fixtures use stand-alone tables behind the same repository interface.

Cross-API effects use the transactional `ops.OutboxEvent`. NLP emits `NlpIntentNormalized.v1`, `NlpIntentMatchReady.v1`, `NlpMatchRequestCompleted.v1`, `NlpFeedbackRecorded.v1`, and `NlpEvaluationRunCompleted.v1` with minimal metadata and no raw intent, feedback, or evaluation sample text. The Core Product API/its workers consume those events to drive notifications, mobile projections, analytics, privacy, or other product workflows.

## Local development

The Development profile uses EF Core InMemory, deterministic fake embeddings, inline embedding processing, and seeded members. It requires no Azure subscription or PostgreSQL server.

The pull-request and environment deployment process is documented in [CI/CD operations](docs/CI_CD.md).

```powershell
dotnet restore Olga.Nlp.sln
dotnet test Olga.Nlp.sln
dotnet run --project src/Olga.Nlp.Api
```

Create or replace an intent. Both WANT and OFFER require 50–1,000 characters after trimming and collapsing whitespace. The same rule applies independently to both fields in primary-intent preview and venture-intent-set save. Invalid lengths return HTTP 400 with `WANT_TEXT_LENGTH_INVALID` or `OFFER_TEXT_LENGTH_INVALID`. Original text storage remains capped at 4,000 characters. A versioned update that only shortens the expiry of an existing GENERAL intent may retain its original legacy text so that members can stop sharing. An existing intent requires the `If-Match` value returned by `GET /v1/intents/{id}`.

```powershell
curl.exe -X POST http://localhost:5000/v1/intents `
  -H "Content-Type: application/json" `
  -H "Authorization: Bearer <session_token>" `
  -d '{"intent_id":"new-want","context_id":"event-001","intent_type":"WANT","text":"Need cold-chain storage for pharmaceutical products in Selangor","expires_at":"2030-01-01T00:00:00Z","category":"cold-chain storage","industry":"pharmaceutical","geography":"Selangor","language":"en"}'
```

Create an idempotent match request:

```powershell
curl.exe -X POST http://localhost:5000/v1/match-requests `
  -H "Content-Type: application/json" `
  -H "Authorization: Bearer <session_token>" `
  -H "Idempotency-Key: req-1001" `
  -d '{"request_id":"req-1001","intent_id":"a-want","context_id":"event-001","limit":7}'
```

`B456` should be returned as an explained reciprocal match. `D111` is blocked and must never be returned. Poll or retrieve the reproducible execution with `GET /v1/match-requests/req-1001`.

## Processing model

Normalization is synchronous. The intent row commits original text, PII-minimized normalized text, normalized hash, language, PII signal, preprocessing version, and `PROCESSING` status together.

Local development uses the deterministic 1,536-dimensional fake provider with `EmbeddingProcessing:Mode=Inline`. Deployed environments use Azure OpenAI with managed identity and `Queued`, which writes `nlp.NlpProcessingJob`; the worker embeds the stored normalized text, applies bounded retries and a lease, and marks the intent `MATCH_READY`. Normal searches reuse stored vectors and never call the embedding provider.

All WANT and OFFER vectors in a comparison must use the same active model version and 1,536 dimensions. Candidate retrieval is bounded to at most 200 eligible candidates before .NET ranking. PostgreSQL persists embeddings as native `vector(1536)` values; application ranking reuses those stored vectors.

## API contracts

Member operations require `Authorization: Bearer <session_token>` issued by Core after verified email/phone sign-in. Core and NLP use the same session database. `X-Member-Id` is ignored. Internal evaluation routes require a workforce platform-admin token and active database admin principal.

- `POST /v1/intents`
- `GET /v1/intents/{intentId}`
- `POST /v1/match-requests`
- `GET /v1/match-requests/{requestId}`
- `GET /v1/events/{eventId}/live-match-count?intent_id={intentId}&threshold={0..1}` - count currently eligible live members at or above the requested score (for example, `0.70` means 70%)
- `POST /v1/matches/{matchResultId}/feedback`
- `POST /v1/matches/search` - compatibility endpoint
- `POST /v1/feedback` - compatibility endpoint
- `POST /v1/matches/score-pair` - internal evaluation only
- `POST /v1/normalize` - internal development/evaluation only
- `POST /v1/internal/evaluation-runs` - approved de-identified datasets only
- `GET /v1/internal/evaluation-runs/{evaluationRunId}`
- `GET /health`
- `GET /ready`

### Live match count

Use the read-only live-count endpoint to populate event filters without creating or persisting a match request:

```http
GET /v1/events/event-001/live-match-count?intent_id=a-want&threshold=0.70&require_reciprocal=false
Authorization: Bearer <session_token>
```

`intent_id` and `threshold` are required. The threshold is a score from `0` to `1`, so `0.70` means 70%; `require_reciprocal` is optional and defaults to `false`. The selected intent must be the caller's active, `MATCH_READY` WANT in the event context. IDs are limited to 64 characters.

The count uses the same eligibility and ranking path as match search: active Live Mode/consent/visibility, shared event context, unexpired compatible embeddings, and block, connection, and suppression exclusions are applied before scoring. Members without a safe deterministic explanation are not counted. No match request or result rows are written, and a `GET` does not require `Idempotency-Key`.

The response includes `count`, `candidates_evaluated`, `candidate_limit_reached`, the applied options, version trace, and `calculated_at`. Evaluation is capped at 200 candidates. When `candidate_limit_reached` is `true`, treat `count` as the count within the bounded candidate set rather than an unbounded event total. Successful responses use `Cache-Control: private, no-store` and vary by member context.

The development deployment uses external HTTPS ingress. Swagger is available at `https://ca-olga-nlp-api-dev.agreeableocean-8bb4ca77.malaysiawest.azurecontainerapps.io/swagger`. External ingress exposes the entire API, not only Swagger; member operations enforce Core-issued sessions, and evaluation routes enforce workforce platform-admin access.

Swagger displays each applicable client header:

| Header | Applies to | Client behavior |
| --- | --- | --- |
| `Authorization` | Member operations | Required: `Bearer <session_token>` issued by Core. |
| `Idempotency-Key` | Stateful `POST` operations | Required, maximum 128 characters. Generate a UUID for each new logical action and reuse it for retries. For match requests and the legacy search endpoint, it must equal `request_id`. |
| `If-Match` | `POST /v1/intents` | Send the ETag returned by `GET /v1/intents/{intentId}` when updating an existing intent; omit it only when creating the intent. |

Errors contain `code`, `message`, and `correlation_id`; unhandled errors return the root exception message in every environment, and `Diagnostics__IncludeExceptionDetails` controls whether they also include `stack_trace`. Foreign-key failures return `RESOURCE_REFERENCE_NOT_FOUND` instead of an unhandled database error. Responses never expose vectors, raw identity subjects, member presence cells, block direction, provider payloads, or moderation detail.

Stateful operations require `Idempotency-Key`. Match requests, evaluation runs, and stopping Anywhere sharing have durable replay handling. General intent/feedback replay semantics remain separate work. Internal evaluation routes use the workforce platform-admin policy and resolve an active database admin principal.

## Match execution and feedback

`nlp.MatchRequest` stores a canonical request hash, actor, intent/context, language/options snapshot, status, preprocessing/model/ranking versions, threshold, candidate count, and completion state. Reusing a request ID with different inputs returns `IDEMPOTENCY_KEY_REUSED`; an exact replay returns the existing status/results.

Each returned result carries its persisted `match_result_id`, 1-based rank, semantic score, reciprocal score when available, final score, label, deterministic reason codes, and all applied versions. Eligibility and active suppression are checked before ranking; a score cannot bypass them.

Feedback labels are controlled: `USEFUL`, `NOT_USEFUL`, or `INAPPROPRIATE`. Corrections append a new row referencing the immediately previous feedback. They never overwrite history. Free-text feedback is length limited and rejected when contact-style PII is detected.

Evaluation runs require workforce platform-admin authorization. They still read only `APPROVED` datasets and `TEST` samples, persist the exact model/ranking versions, and return aggregate metrics rather than sample text or private report locations.

## Production configuration

- Configure `ConnectionStrings__PostgreSql` for the PgBouncer endpoint and set `EmbeddingProcessing__Mode=Queued`.
- Configure `AzureOpenAI__Endpoint`, `AzureOpenAI__DeploymentName`, and `AzureOpenAI__ModelVersion`; set each workload's user-assigned identity through `AzureOpenAI__ManagedIdentityClientId` or `AZURE_CLIENT_ID`. The model version must match the active `nlp.nlp_model_version` database record.
- Require verified member sessions and workforce administration policies; use managed identity for Azure service access.
- Keep API/worker/migration database identities separate and grant least privilege by schema/function.
- Keep intent text, vectors, identity values, presence, provider payloads, and feedback text out of telemetry.
- Use private endpoints, Key Vault, Application Insights/OpenTelemetry, retry/dead-letter monitoring, and the approved retention/privacy workflows.

Database DDL and migrations are intentionally maintained in the separate database repository. The
current deployment baseline is schema v2.6; its `nlp` tables, controlled functions, and approved
Core projections must remain compatible with the EF mappings and parameterized Npgsql operations in
this repository. The v2.5 and v2.6 migrations change Core profile-image and outbox state only.

## Stop Anywhere sharing

Authenticated members call `POST /v1/intents/stop-sharing` with an `Idempotency-Key` and no body. A 204 confirms that all of the caller’s GENERAL intents are inactive and expired, and their pending/running embedding jobs have been retired. Event and venture contexts are unchanged. Retries reuse the same key; an old replay cannot stop a later session. The existing `ops.idempotency_record` ledger is used, so no schema migration is required. Deploy this API before the mobile client that calls it.
