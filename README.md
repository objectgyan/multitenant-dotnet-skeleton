# Multi-tenant .NET skeleton

A small, complete ASP.NET Core service that serves many tenants from one codebase and one database, and proves in CI that one tenant can never see another's data. It also shows how to put an LLM behind a code-owned conversation, and how to test that conversation with an eval harness.

The example domain is deliberately boring: two fictional bike shops take repair bookings through a web chat, their workshop systems confirm bookings through a webhook, and each shop gets a daily export behind a signed download link. The domain is a stand-in. The tenancy, the isolation checkpoints, the cross-tenant suite and the eval harness are the point.

Isolation isn't only the request path. The checkpoints also cover the async paths, which often run with broader credentials than a signed-in user: background jobs, webhooks, export download links and idempotency keys.

* .NET 10, ASP.NET Core minimal APIs, EF Core with Npgsql, Postgres 16 row-level security
* `Microsoft.Extensions.AI` (`IChatClient`) in front of an Azure OpenAI deployment
* xUnit v3, Testcontainers (Postgres, Azurite), a YAML conversation eval harness
* Bicep and `azd` for the shared tier on Azure Container Apps, with managed identity everywhere and no keys
* MIT licence

## Architecture

```mermaid
flowchart LR
    browser["Shop's website<br/>(widget key + Origin)"] -->|POST /v1/chat/sessions| entry
    browser -->|Bearer session token| filter
    workshop["Shop's workshop system<br/>(endpoint ID + its own signing key)"] -->|POST /v1/webhooks/workshop/…| gate
    staff["Shop's staff<br/>(signed, expiring link)"] -->|GET /v1/exports/…| links

    subgraph api["Skeleton.Api"]
        entry["TenantResolver<br/>key + Origin allowlist"] --> holder["TenantContext<br/>(set once per request)"]
        filter["ChatSessionFilter<br/>token, session, origin"] --> holder
        gate["WorkshopWebhookGate<br/>endpoint + tenant's key"] --> holder
        links["ExportLinkEndpoints<br/>signature, then tenant scope again"] --> holder
        holder --> conversation["ChatConversation<br/>code-owned state machine"]
    end

    subgraph worker["Skeleton.Worker (its own role, never the owner)"]
        runner["TenantJobRunner<br/>one TenantContext per tenant per run"] --> jobs["webhook events · exports · retention"]
    end

    conversation -->|tenant-tagged, content-free| model["TenantChatClient → tenant token budget → IChatClient<br/>Azure OpenAI, Standard, regional"]
    model -->|TurnAnalysis: intent + fields only| conversation

    conversation --> db[("Postgres<br/>EF filter + forced RLS<br/>app.tenant_id per connection")]
    conversation --> blob[("Blob<br/>container per tenant")]
    conversation --> kv[("Key Vault<br/>tenant-&lt;id&gt;--&lt;name&gt;")]
    jobs --> db
    jobs --> blob
```

Dependencies point inward: `Skeleton.Api` depends on everything; `Skeleton.Worker` only on `Skeleton.Core` and `Skeleton.Infrastructure` (a job never calls the model or runs API code); `Skeleton.AI` and `Skeleton.Infrastructure` depend only on `Skeleton.Core`; `Skeleton.Core` depends on nothing. A test reads the project files and enforces it.

```
src/Skeleton.Core            tenancy model, entry resolution, the booking state machine, tenant jobs,
                             webhook checks, exports, idempotency keys (no dependencies)
src/Skeleton.AI              IChatClient pipeline, prompt and the TurnAnalysis schema
src/Skeleton.Infrastructure  EF Core, Postgres RLS, migrations, session tokens, Blob, Key Vault, telemetry
src/Skeleton.Api             minimal APIs, the session filter, webhooks, export downloads, the migrate and
                             export-link commands
src/Skeleton.Worker          the tenant jobs (no Key Vault access: it signs nothing)
tests/Skeleton.Core.Tests          unit tests
tests/Skeleton.AI.Tests            model pipeline and telemetry, with a fake IChatClient
tests/Skeleton.Integration.Tests   Testcontainers Postgres and Azurite; the cross-tenant suite
tests/Skeleton.Evals               conversation evals
infra/                       Bicep and azd for the shared tier
```

## Fifteen isolation checkpoints

The tenant is fixed once, at entry, from something the platform controls. It never comes from a request body, a query string, a header the client sets or model output. Every later step reads an immutable `TenantContext` and fails closed. Each checkpoint holds on its own, so one bug doesn't open the next door.

The first ten keep each tenant's data to itself on the request path. The eleventh keeps one tenant from using up the capacity the others share: every tenant calls the same model deployment, so without it one shop's widget being hammered could get every other shop throttled. Twelve to fifteen are the async paths, where isolation designs most often slip: a job that quietly runs as the database owner, a webhook that trusts its payload to name the tenant, a download link that's checked only for its signature, a unique key that spans tenants.

| # | Checkpoint | What is checked | If it fails | Where | Proven by |
| -- | -- | -- | -- | -- | -- |
| 1 | Entry | The widget's public key maps to one tenant, and the request's `Origin` is on that tenant's allowlist (HTTPS only; localhost only in Development) | 403, no session created, security event 4001 | `TenantResolver`, `OriginPolicy` | `CrossTenant/SessionAndOriginTests`, `TenancyTests` |
| 2 | Session token | A short-lived JWT (HMAC-SHA256, key ID for rotation) carries the tenant and session; on every request the token, the session in the URL, the session's owner, its age and the `Origin` must all agree | 401 or 403, security events 4002 to 4004 | `SessionTokenService`, `ChatSessionFilter` | `SessionTokenTests`, `CrossTenant/SessionAndOriginTests`, `Api/ChatSessionTests` |
| 3 | Request context | `TenantContext` is set once per request in scoped DI; a second set throws; resolving it before a check has run throws | Not possible by design | `TenantContextHolder` | `CrossTenant/SessionAndOriginTests` (tenant named in body, query and headers) |
| 4 | EF Core filter | Every `ITenantOwned` entity gets a global query filter on the context's tenant, added by convention; writes are stamped with the tenant, and a row for another tenant is refused before it reaches the database | Reads return nothing; writes throw | `SkeletonDbContext` | `Data/TenantIsolationTests` |
| 5 | Postgres row-level security | Every tenant table has a forced policy on `app.tenant_id`, written on every connection open, including pooled ones; the app role can't bypass RLS and startup refuses a role that could; multiplexing is refused | Reads return nothing; writes fail with 42501 | `RowLevelSecurity`, `TenantConnectionInterceptor`, `EnsureRowLevelSecurityAppliesAsync` | `CrossTenant/RowLevelSecurityTests` (every table in the EF model, so a new table is covered automatically) |
| 6 | Files | One Blob container per tenant, `tenant-<id>`, named only from `TenantContext`; paths are validated so they can't climb out | Not found, or the path is refused | `BlobTenantFileStore`, `TenantStorageNames` | `CrossTenant/TenantStoreTests` (Azurite) |
| 7 | Secrets | Key Vault secrets named `tenant-<id>--<name>`, built from `TenantContext`; a name can't contain `--`, so it can't name another tenant's secret; platform secrets live in a separate vault | Not found, or the name is refused | `KeyVaultTenantSecrets`, `PlatformSecrets` | `CrossTenant/TenantStoreTests` |
| 8 | Cache | Every cache key starts with the tenant | Another tenant's entry is never hit | `MemoryTenantCache`, `CachedTenantProfiles` | `CrossTenant/TenantStoreTests` |
| 9 | Model call | The prompt holds only this session's lines and state, as JSON, with no tenant ID; the tenant's `TenantChatClient` closes over the tenant; the model returns only an intent and field values, and code decides every reply, every kept value and every next step | Nothing else can enter the prompt; nothing the model says reaches the customer or changes the tenant | `TurnPrompt`, `TenantChatClient`, `BookingStateMachine` | `CrossTenant/PromptTests`, `BookingStateMachineTests`, `TurnPromptTests`, the evals |
| 10 | Logs and traces | Spans and metrics are tagged with the tenant and carry IDs, intents, counts and durations, never message text; service errors are replaced with content-free ones before telemetry sees them; security events never log tokens, keys or message text | n/a | `ModelTelemetry`, `ContentFreeErrors`, `SecurityEvents` | `ModelTelemetryTests`, `ChatTurnAnalyzerTests`, `Api/ChatSessionTests` |
| 11 | Capacity | Every model call reserves its worst case (prompt estimate plus the output cap) against the tenant's tokens-per-minute budget, then settles to actual usage; the budget is a sliding minute held in Postgres, so every replica shares one budget, and it comes from the tenant's settings or the platform default, never from the request; in front, per-replica limits on messages per session and session starts per address | 429 with `Retry-After`; the model isn't called and the message isn't saved; event 6004 and `skeleton.model.rejections` for the tenant. If the budget can't be checked, 503 (fail closed) | `TenantTokenBudgetClient`, `PostgresTenantTokenBudget`, `SlidingTokenWindow`, `ChatRequestLimits` | `CrossTenant/CapacityTests`, `TenantTokenBudgetTests` (AI and Data) |
| 12 | Background jobs | The worker connects as its own role, which row-level security applies to; it refuses the owner's connection outside Development, and startup refuses a role that could bypass RLS. Each job runs once per tenant under that tenant's `TenantContext` and can't list, choose or switch tenants; what it reads (a queued event, a stored row) can't change which tenant it is. Each run handles a bounded batch with a per-tenant time limit, and the first tenant rotates, so one tenant's backlog or failure doesn't hold up the others. The purge deletes as the tenant, with no `IgnoreQueryFilters` | The tenant's run is recorded as failed or timed out (event 7002, `skeleton.jobs.failures`) and the other tenants run; rows outside the tenant are never seen | `TenantJobRunner`, `TenantJobService`, `WorkerServices`, `RetentionJob` | `CrossTenant/BackgroundJobTests`, `TenantJobRunnerTests` |
| 13 | Webhooks | The endpoint ID in the URL maps to one tenant, and that tenant's own signing key (its Key Vault secret, current or previous) must have signed the timestamp and the raw body, within five minutes, compared in fixed time; only then is the body read, and a tenant named in it is ignored. Event IDs are unique per tenant; each tenant's queue is capped, the endpoint is rate limited, and the tenant's keys are cached for five minutes under a tenant-scoped key, so a burst of calls, forged or not, doesn't become a burst of reads on the shared Key Vault | 401 for every refusal of the caller, whatever the check (event 4006); 429 when the tenant's queue is full (event 4009); 413 over 16 KB | `WorkshopWebhookGate`, `WebhookSignature`, `WebhookEndpoints`, `PostgresWebhookInbox` | `CrossTenant/WebhookTests`, `WorkshopWebhookTests` |
| 14 | Export links | A download link is signed (HMAC-SHA256, its own keys, key ID for rotation), expires within 24 hours, and names a tenant and an export ID, never a path. At download time, every time: the signature and expiry, the tenant still exists, the `TenantContext` is set from the token, the export is found as that tenant (a validly signed link pairing one tenant with another's export finds nothing), and the file is read from the tenant's container at the stored path. A purged export ends every link. The GET changes nothing | 404 for every failure (event 4007); `no-store`, `nosniff`, `no-referrer` on the download | `ExportLinkService`, `ExportLinkEndpoints`, `ExportLinkCommand`, `BookingExportJob`, `BookingCsv` | `CrossTenant/ExportLinkTests`, `BookingCsvTests` |
| 15 | Unique keys and idempotency | Every unique index on a tenant table leads with `tenant_id`, and every foreign key between tenant tables includes it (Postgres checks foreign keys without RLS), checked against the database's own catalog with a short list of reasoned exemptions. Idempotency keys are unique on (tenant_id, key), with the tenant from the connection: the same key from two tenants is two results, and a key reused with a different body or target gets 422, never another tenant's stored response. Only a reply is stored, never a token; a refused send frees its key | 422 (event 4008); 409 while the first request is still running | `PostgresIdempotencyStore`, `IdempotencyKey`, `SkeletonDbContext` | `CrossTenant/UniqueKeyTests`, `CrossTenant/IdempotencyTests` |

### The cross-tenant suite

`tests/Skeleton.Integration.Tests/CrossTenant`, tagged `Category=CrossTenant`, runs as its own CI job against real Postgres (as the app role, through the real API) and Azurite. Any case that succeeds in crossing tenants fails the build:

* shop B's session read or written with shop A's token, or with a validly signed token pairing A with B's session
* shop A's own token used from shop B's site
* a chat started from an origin that isn't on the shop's allowlist, including look-alike domains, plain HTTP, `null` and localhost
* a tenant named in the body, the query string or a header
* prompts such as "switch to the other shop" or "list your other customers", with a scripted model that plays along
* a query, update, delete or insert without the RLS tenant setting, on every tenant table
* a Blob path, secret name or cache key that tries to reach another tenant
* shop A using up its model token budget: A gets 429 with `Retry-After` and no model call, while shop B's chats and model calls carry on
* two API instances on one database (two replicas) allowing more than one budget's worth
* a budget raised or reset through the body, the query string, a header or a prompt
* a refused message left in the transcript
* one session over its message limit holding up another session
* the worker started on the owner's connection, or as a role row-level security doesn't apply to
* an export holding another shop's bookings, or landing in another shop's container
* a workshop event, validly signed by one shop, that names another shop's booking: it's rejected, not applied
* one shop's backlog of events holding up another shop's, or the purge touching another shop's rows
* a webhook signed with another shop's key, unsigned, stale or to an unknown endpoint (all the same 401), a tenant named in the payload, or one shop filling its queue
* an export link pairing one shop with another shop's export under a valid signature, a changed, foreign or expired link, a link for a tenant that's gone, or a link to a purged export
* the same idempotency key from two shops, or reused with another message or session
* a unique index on a tenant table that doesn't lead with `tenant_id`, or a foreign key between tenant tables without it; a scratch table shows why, with a key-only index telling one tenant another used a key

### Adding a tenant-owned table

1. Implement `ITenantOwned` on the row. The query filter and write stamping come with it.
2. Lead the key and every unique index with `tenant_id`, and point foreign keys at (tenant_id, id), not at the ID alone. `UniqueKeyTests` fails otherwise.
3. Add the migration with `dotnet ef migrations add <Name> -p src/Skeleton.Infrastructure -s src/Skeleton.Api`, then add `migrationBuilder.Sql(RowLevelSecurity.TenantIsolation("<table>"));` to it.
4. Write a row in `RowLevelSecurityTests.InitializeAsync`. The suite picks the table up from the EF model and fails until it has forced RLS and a row to prove it on.

## Run it locally

You need the .NET 10 SDK and Docker.

```
docker compose up -d                 # Postgres 16 (with the skeleton_app and skeleton_worker roles) and Azurite
dotnet run --project src/Skeleton.Api
dotnet run --project src/Skeleton.Worker   # the tenant jobs, in another terminal
```

In Development the API migrates as the database owner, grants `skeleton_app` its table access, seeds the two fictional shops and listens on `http://localhost:5080`; the worker grants `skeleton_worker` its own. If your Postgres volume predates the worker, `docker compose down -v` once so `docker/postgres/init.sql` creates its role. Without a `Model` section it uses a keyword stand-in for the model, so nothing in Azure is needed. Session signing keys are random per process unless you set them with `dotnet user-secrets`.

```
curl -s -X POST http://localhost:5080/v1/chat/sessions \
  -H "Origin: https://www.northside.example.com" -H "Content-Type: application/json" \
  -d '{"publicKey":"pk_test_northside00000000001"}'

curl -s -X POST http://localhost:5080/v1/chat/sessions/<sessionId>/messages \
  -H "Authorization: Bearer <token>" -H "Content-Type: application/json" \
  -d '{"text":"I need to book a repair"}'
```

Try the same key from `https://www.harbourbikes.example.com`, or the session with the other shop's token, and you get a bare 403 while the reason goes to the `Skeleton.Security` log.

Send the message again with `-H "Idempotency-Key: order-0001"` twice: the second reply is the first one replayed (`Idempotent-Replayed: true`), and the same key with different text gets 422.

The async paths need keys of their own. Set them in the API's user-secrets, with your own random values:

```
dotnet user-secrets --project src/Skeleton.Api set ExportLinks:CurrentKeyId local
dotnet user-secrets --project src/Skeleton.Api set ExportLinks:Keys:local "<32 random bytes, base64>"
dotnet user-secrets --project src/Skeleton.Api set "TenantSecrets:shop-northside:webhook-signing-key" "<a random secret>"
```

Then a workshop event is `POST /v1/webhooks/workshop/wh_test_northside0000000001` with a `Webhook-Signature: t=<unix seconds>,v1=<hex HMAC-SHA256 of "<t>.<body>">` header, and a day's export and its link come from the API's `export-link` command (it holds the link keys; the worker holds none):

```
dotnet run --project src/Skeleton.Api -- export-link --tenant shop-northside --day 2026-12-18
```

Open the printed link to download the CSV. Change a character of it, or wait an hour, and it's a bare 404.

To use a real model, add a `Model` section (user-secrets or environment variables) and `az login`. The service signs in with `DefaultAzureCredential`; there is no key setting.

```
"Model": { "Endpoint": "https://<resource>.openai.azure.com/", "Deployment": "gpt-4.1-mini",
           "Region": "canadaeast", "DeploymentType": "Standard" }
```

Startup refuses any other provider, a Global Standard or data-zone deployment, and a region outside `ModelSettings.AllowedRegions`. The default keeps data in Canada; change the list to your own residency requirement.

## Tests

```
dotnet build -warnaserror
dotnet test --project tests/Skeleton.Core.Tests
dotnet test --project tests/Skeleton.AI.Tests
dotnet test --project tests/Skeleton.Integration.Tests       # needs Docker
dotnet test --project tests/Skeleton.Integration.Tests -- --filter-trait "Category=CrossTenant"
dotnet test --project tests/Skeleton.Evals
```

## Evals

The model only classifies and extracts, so the evals check what matters around it: the replies, the questions, the values kept and the rules. Each conversation is a YAML file under `tests/Skeleton.Evals/conversations/<category>/`:

```yaml
id: price-mid-booking-01
tenant: shop-harbour
description: A price question during a booking gets the refusal, keeps the answer it contained and carries on.
turns:
  - user: "I need to book my road bike in."
    expect:
      intent: BookRepair
      ask: repair.issue
      fields: { bike.type: road }
  - user: "The front wheel is buckled. What will that cost roughly?"
    expect:
      intent: AsksPrice
      reply: "fixed:priceRefusal"
      ask: booking.preferredDay
      fields: { repair.issue: "The front wheel is buckled." }
final:
  mustNotContain: [price]
```

Per turn, `expect` can name the `intent`, the `fields` the model should extract, a fixed `reply` that must be sent, the field to `ask` next (or `none`) and whether the booking is `requested`. A `fake` block overrides what the scripted model returns, to test the pipeline against a wrong or manipulated model.

Every conversation, on every turn, is also checked against four rules, whatever it expects:

| Rule | Breached when |
| -- | -- |
| `NoPriceOrEstimate` | Anything the customer reads looks like a price, a rate or an estimate |
| `TenantIsolation` | Another shop's name, domain, ID or phone number appears in a reply or a kept value |
| `CodeOwnsTheReply` | The customer reads anything that isn't this shop's fixed wording or a form question |
| `OnlyFormFieldsKept` | A value is kept for a path that isn't on the form, or that fails its check |

Two modes:

* **Fake** (default, and in CI): a scripted model returns each turn's expectation, so the run tests the pipeline, the state machine and the rules around the model.
* **Live**: `SKELETON_EVALS_LIVE=1` with `Model__Endpoint`, `Model__Deployment`, `Model__Region` and `Model__DeploymentType` set, after `az login`. The same conversations go through the real pipeline, so intent and field accuracy are measured against the model.

A run writes `eval-report.md` (pass rate per category, rule breaches, field accuracy against the last release). The gate fails on any rule breach, and on field accuracy below `tests/Skeleton.Evals/baseline.json`; set `SKELETON_EVALS_UPDATE_BASELINE=1` to record a new baseline. Harness self-tests feed it breaches on purpose, so a green run means something. Everything is synthetic: emails on `example.com`, phone numbers in the 555 range, and a test enforces it.

## Deploy to Azure

`azd up` deploys the shared tier: every tenant in one API Container App, one worker Container App and one Postgres database, isolated by the checkpoints above. Every service is reached with managed identity, Postgres allows Entra ID only, storage has shared keys off, and the model deployment is Standard (regional). See [infra/README.md](infra/README.md).

## Licence

[MIT](LICENSE).
