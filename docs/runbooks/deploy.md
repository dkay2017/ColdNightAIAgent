# Runbook — deploy to Azure (`azd up`)

Everything lives in one resource group, created by `infra/main.bicep`:
Log Analytics + Application Insights (key ingestion off) · managed identity · Cosmos DB serverless (keyless) · Key Vault (RBAC) · Container Registry (Basic) ·
Container Apps environment + **API app** + **scheduled forecast-check job** · Static Web App (Standard).
No passwords or keys: the API reaches Cosmos, the registry, telemetry and the model with its managed identity. The one string that must exist (telemetry connection string) is a Key Vault reference.

## Prerequisites
- Azure subscription where you can create resources and role assignments (Owner, or Contributor + User Access Administrator).
- `az`, `azd`, .NET 8 SDK, PowerShell 7 (`pwsh`) or Windows PowerShell. **Docker is not needed**: the image is built in Azure.
- Optional: an existing Foundry / Azure OpenAI account with a chat model deployment (for the wording polish).

## One command
```powershell
./scripts/deploy.ps1 -Environment coldnight-dec -Location uksouth
# with the model:
./scripts/deploy.ps1 -Environment coldnight-dec -Location uksouth `
   -FoundryAccount <account> -FoundryResourceGroup <rg> -ModelDeployment <deployment> -ModelEndpoint https://<account>.openai.azure.com
```
The script: checks sign-in → **runs tests and the evaluation (deployment stops if the gate fails)** → `azd up`.
`azd up` provisions, builds the image remotely, deploys the API and the pages (pages point at the API via `scripts/set-web-config.ps1`),
publishes the latest evidence with the pages, and points the scheduled job at the new image (`scripts/post-deploy.ps1`).

Preview first: `./scripts/deploy.ps1 -Environment coldnight-dec -Location uksouth -Preview`

## Verify
```powershell
azd env get-values        # API_URL, WEB_URL, ...
./scripts/smoke-test.ps1 -Api <API_URL> -Web <WEB_URL>
```
Open `<WEB_URL>` (dashboard) and `<WEB_URL>/evidence.html`.

## Gather evidence from the deployed system
1. Run the smoke test (it creates a plan, approves it, records an outcome).
2. Dashboard: run the demo flow in `docs/runbooks/local-demo.md` and capture screenshots.
3. Azure portal → Application Insights → Transaction search / Traces: one trace per plan, one span per agent (`ColdNight.Agents`). Screenshot one.
4. Azure portal → Cosmos DB → Data Explorer: `ledger`, `memory`, `plans`. Screenshot the ledger of one approval.
5. Container Apps → Jobs → `caj-coldnight-watch-*` → Execution history: the scheduled forecast checks.
6. Foundry portal (if a model is used): the deployment, traces, and an Evaluations run on the wording.
7. Re-run `./scripts/evidence.ps1` with `MODEL__ENDPOINT` set to include the single-prompt AI comparison, then `azd deploy web`.

## Configuration
| Setting (azd env) | Meaning |
|---|---|
| `TRIGGER_SWEP_C`, `TRIGGER_SEVERE_C`, `TRIGGER_NIGHTS` | Council trigger. **Confirm with the council's own policy.** |
| `FOUNDRY_ACCOUNT_NAME`, `MODEL_DEPLOYMENT_NAME`, `MODEL_ENDPOINT` | Optional model for wording polish. Empty = offline mode. |
| `STATIC_WEB_APP_SKU` | `Standard` (default; the Free tier is not used). |
| `STATIC_WEB_APP_LOCATION` | `centralus` (default in deploy.ps1). Allowed: centralus, eastus2, westus2, westeurope, eastasia. |

Cost is close to zero when idle (serverless Cosmos, Container Apps Consumption; Static Web App Standard is a small fixed monthly fee). The API keeps one replica so in-flight plans survive. Record the real monthly cost after the first week.

## Teardown
`azd down --purge`

## Known limits (be honest in the submission)
- Deployed and smoke-tested on 10 Dec 2026 (DkaySubscription, `rg-coldnight-dec2026`). Fixes found while deploying: Static Web App region (West Europe refused new customers; use `STATIC_WEB_APP_LOCATION=centralus`), job name length (32 max), hook paths, post-deploy script exit-code check.
- On PCs where antivirus/proxy re-signs TLS, `az` fails with CERTIFICATE_VERIFY_FAILED: run `. ./scripts/fix-az-tls.ps1` first (verification stays on).
- Plans in flight live in the API's memory (single replica); a restart loses unapproved plans. Approved plans, the ledger and memory are in Cosmos.
- API CORS is open for the demo. Add authentication before any real use.
- The first provisioning uses a placeholder image until `azd deploy` replaces it.
