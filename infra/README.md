# infra

Bicep and azd for the shared tier: every tenant in one deployment, one API container app, one worker container app, one Postgres database. Every service is reached with Entra ID through managed identities; no setting holds a password, key or secret.

## What's deployed

One resource group, `rg-skel-<env>`. Names end in a token derived from the subscription and `environmentName`.

| Resource | Notes |
| -- | -- |
| Virtual network | `snet-apps` for Container Apps; `snet-postgres` delegated to Postgres, with a private DNS zone |
| Container Apps environment | Consumption workload profile on `snet-apps`; logs to Log Analytics through diagnostic settings (no workspace key) |
| `ca-skel-api` | The API. External HTTPS ingress on port 8080, 1 to 5 replicas, `/healthz` probes |
| `ca-skel-worker` | The tenant jobs (webhook events, booking exports, retention). No ingress, one replica by default |
| `caj-skel-migrate` | Manual job: the API image with `migrate`, run after every deploy |
| Container registry | Basic, no admin user; azd builds the image in it (`remoteBuild`) |
| Postgres Flexible Server 16 | Private subnet only, Entra ID only (passwords off), database `skeleton` |
| Key Vault `kv-skel-p-…` | Platform secrets: the session and export link signing keys |
| Key Vault `kv-skel-t-…` | Tenant secrets, `tenant-<id>--<name>`, such as each tenant's webhook signing key |
| Storage | Blob; shared keys and public blobs off; no soft delete |
| Log Analytics, Application Insights | Local auth off; readable only by the named people |
| Azure AI Services in `modelLocation` | Keys off; one Standard (regional) model deployment, no automatic version upgrades |

### Identities

| Identity | Can |
| -- | -- |
| `skel_api_…` | Pull images; read both vaults (Key Vault Secrets User); read and write blobs; call the model (Cognitive Services OpenAI User); send telemetry; sign in to Postgres as its own role |
| `skel_worker_…` | Pull images; read and write blobs; send telemetry; sign in to Postgres as its own role. No Key Vault (it signs nothing), no model |
| `skel_migrator_…` | Pull images; Postgres Entra admin (creates the API's and the worker's roles, owns the tables) |
| The person running azd | Key Vault Secrets Officer on the platform vault, to seed it |
| `SKEL_INSIGHTS_READER_IDS` | Read Application Insights and Log Analytics |

The identity names are also their Postgres role names. The API's and the worker's roles are ordinary roles: no superuser or `BYPASSRLS`, and they own no tables, so row-level security applies to both. A background job gets no rights a request doesn't have: the worker never holds the owner's connection (the template check fails if it gets `ConnectionStrings__SkeletonMigrations`, `Postgres__AppRoles`, the model, either Key Vault or a Key Vault role), and it refuses to start on a role that could bypass row-level security.

## Tenant isolation in the shared tier

| Data | Isolated by |
| -- | -- |
| Rows | Postgres row-level security on every tenant-owned table, plus an EF Core query filter |
| Files | One Blob container per tenant, `tenant-<id>`, created by the app |
| Secrets | Key Vault secrets named `tenant-<id>--<name>` in the tenant vault |
| Model capacity | A tokens-per-minute budget per tenant, shared by every API replica through Postgres (`tenant_token_windows`, with row-level security), plus per-replica request limits |
| Background jobs | The worker's own role; one `TenantContext` per tenant per run, a bounded batch and a time limit each |
| Webhooks | An endpoint ID per tenant (in its settings) and its own signing key, `tenant-<id>--webhook-signing-key` in the tenant vault; a capped queue per tenant |
| Exports | In the tenant's own container; links signed with the platform's export link keys, checked against the tenant at download time |

### Model capacity per tenant

Every tenant calls the one model deployment (`SKEL_MODEL_CAPACITY`, 50K tokens a minute by default). Each tenant's calls are held to its own budget, so one busy or abused tenant gets 429s instead of using the deployment up for the others.

| Setting | Where | Default |
| -- | -- | -- |
| `ModelBudget__DefaultTokensPerMinute` | API app setting | `15000` (5,000 to 1,000,000) |
| `modelBudget.tokensPerMinute` | a tenant's settings document (`tenant_settings`) | the default above |
| `RateLimits__MessagesPerMinutePerSession` | API app setting | `20` |
| `RateLimits__SessionStartsPerMinutePerIp` | API app setting | `30` |

* A turn reserves about 2,000 to 3,000 tokens and uses about 1,300, so 15,000 is roughly ten turns a minute per tenant. Raise a busy tenant's own budget rather than the default.
* Keep the sum of the budgets of tenants likely to be busy at once within the deployment's capacity. The budgets stop one tenant from crowding out the others; they don't add capacity.
* The request limits are per replica, so with 5 replicas a client can get up to 5 times them. They cap bursts; the token budget is the guarantee.
* If Postgres can't be reached, model calls are refused with a 503 rather than allowed unmetered.
* In production, put a gateway in front of the model as an outer backstop: Azure API Management's LLM token-limit policy, keyed by the tenant, enforces a token rate before a request reaches the deployment, and survives an application bug. It isn't in this template, because it adds cost and provisioning time a sample doesn't need.

## Regions

`location` (everything but the model) allows `canadacentral` and `canadaeast`; `modelLocation` allows only `canadaeast`. The model deployment is always Standard (regional), so prompts are processed in that region; Global Standard and data-zone deployments aren't offered. To use other regions, widen the allowed lists in `main.bicep` (`location`, `modelLocation`), `modules/model.bicep` (`location`) and `tests/check_template.py` (`ALLOWED_APP_REGIONS`, `ALLOWED_MODEL_REGIONS`) together.

## Prerequisites

* The Azure Developer CLI (`azd`) and the Azure CLI (`az`), both signed in; `openssl` on macOS and Linux.
* Owner, or Contributor plus User Access Administrator (or Role Based Access Control Administrator), on the subscription: the template assigns roles.
* Standard quota for the model (default gpt-4.1-mini, 50K tokens per minute) in `modelLocation`. Check it under Azure AI Foundry > Quotas before the first run.

## Deploying

```
azd auth login
az login
azd env new dev
azd env set AZURE_LOCATION canadacentral
azd env set SKEL_INSIGHTS_READER_IDS '["<your Entra object id>"]'
azd up
```

`azd up` runs, in order:

1. `preprovision`: checks the Azure CLI is installed and signed in.
2. Provision `infra/main.bicep` with `infra/main.bicepparam`. The API starts on a placeholder image.
3. `postprovision`: seeds the platform secrets once, `platform--SessionTokens--Keys--k1` and `platform--ExportLinks--Keys--k1` (32 random bytes each, base64), and their `CurrentKeyId`s = `k1`. Values pass through a temporary file, never a command line; existing secrets are left alone.
4. Deploy: builds the API and worker images in the registry and rolls them out.
5. `postdeploy`: runs the migrate job (below) and fails the deploy if it fails.

On the very first deploy the API and the worker restart a few times until the migrate job has created their Postgres roles.

## The migrate job

`caj-skel-migrate` runs the API image with the argument `migrate` as the migrator identity, the database's Entra admin. It creates the API's and the worker's Postgres roles, each bound to its identity's object ID (`Postgres__AppRoles`), applies the EF Core migrations as the table owner, and grants both table access. The postdeploy hook points it at the image the API is running, starts it and waits up to 15 minutes. To run it by hand:

```
az containerapp job start -g <group> -n caj-skel-migrate
```

Its logs are in Log Analytics, `ContainerAppConsoleLogs_CL`.

## Adding tenant secrets

The API reads tenant secrets; nobody writes them by default. Grant yourself Key Vault Secrets Officer on `kv-skel-t-…` and add `tenant-<id>--<name>`.

A tenant whose workshop system posts webhooks needs `webhooks.endpointId` in its settings (`wh_live_` plus 16 to 64 letters or digits) and its signing key as `tenant-<id>--webhook-signing-key`. To rotate it, copy the current key to `tenant-<id>--webhook-signing-key-previous`, set the new one as `tenant-<id>--webhook-signing-key`, switch the tenant's system over, then delete `-previous`. Both keys verify in the meantime.

## Export links

`az containerapp exec -g <group> -n ca-skel-api --command "dotnet Skeleton.Api.dll export-link --tenant <id> --day <yyyy-MM-dd>"` prints a download link valid for an hour (`--hours` up to 24), making the day's export first if the worker hasn't yet. It runs in the API image because the API holds the link keys; `Links__BaseUrl` gives it the API's own address. The link is a credential while it lasts: send it only to the tenant's own staff. Deleting the export (the retention job does after 30 days) ends every link to it.

## Rotating the session signing key

1. Add `platform--SessionTokens--Keys--k2` (32 random bytes, base64) to the platform vault.
2. Set `platform--SessionTokens--CurrentKeyId` to `k2`.
3. Restart the API (it reads platform secrets at startup).
4. After 30 minutes, when tokens signed with `k1` have expired, delete `platform--SessionTokens--Keys--k1` and restart again.

Signing keys only ever come from the vault; the template check fails if an app setting named `SessionTokens__*` or `ExportLinks__*` appears.

The export link keys (`platform--ExportLinks--…`) rotate the same way: restart the API, and delete the old key after a day, when links signed with it have expired.

## Parameters (`azd env set`)

| Name | Parameter | Default |
| -- | -- | -- |
| `AZURE_ENV_NAME` | `environmentName` | `dev` |
| `AZURE_LOCATION` | `location` | `canadacentral` |
| `AZURE_PRINCIPAL_ID` / `AZURE_PRINCIPAL_TYPE` | `principalId` / `principalType` | set by azd / `User` |
| | `modelLocation` | `canadaeast` |
| `SKEL_INSIGHTS_READER_IDS` | `insightsReaderIds` | `[]` (JSON array of object IDs) |
| `SKEL_INSIGHTS_READER_TYPE` | `insightsReaderType` | `User` (or `Group`) |
| `SKEL_POSTGRES_ADMINS` | `postgresAdmins` | `[]`; break-glass: `[{"objectId":"…","name":"…","type":"User"}]` |
| `SKEL_POSTGRES_SKU` | `postgresSkuName` | `Standard_B1ms` |
| `SKEL_POSTGRES_TIER` | `postgresSkuTier` | `Burstable` |
| `SKEL_POSTGRES_HA` | `postgresHighAvailability` | `Disabled` |
| `SKEL_POSTGRES_BACKUP_DAYS` | `postgresBackupRetentionDays` | `7` |
| `SKEL_MODEL_NAME` | `modelName` | `gpt-4.1-mini` (or `gpt-4o`) |
| `SKEL_MODEL_CAPACITY` | `modelCapacity` | `50` (thousands of tokens per minute) |
| `SKEL_API_MIN_REPLICAS` / `SKEL_API_MAX_REPLICAS` | `apiMinReplicas` / `apiMaxReplicas` | `1` / `5` |
| `SERVICE_API_IMAGE_NAME` | `apiImage` | set by azd after the first deploy |
| `SERVICE_WORKER_IMAGE_NAME` | `workerImage` | set by azd after the first deploy |
| `SKEL_WORKER_REPLICAS` | `workerReplicas` | `1` (1 to 3) |

## Checks

```
az bicep build --file infra/main.bicep --outfile main.json
az bicep lint --file infra/main.bicep
python infra/tests/check_template.py main.json
```

The script fails if the model deployment isn't Standard or could run outside the allowed regions; if Postgres allows passwords or public access; if Storage allows shared keys or public blobs; if a vault isn't RBAC with purge protection; if the registry, AI Services or monitoring resources allow keys or local auth; if the template fetches or writes a credential; if a broad role is assigned; if the API or the migrate job is missing a setting; or if a signing key appears in app settings.

## Not covered

* Private endpoints for Key Vault, Storage and AI Services: they are reached over public endpoints with Entra ID only. Postgres has no public endpoint.
* A custom domain and certificate for the API: the default `*.azurecontainerapps.io` name is used.
