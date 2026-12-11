# infra — Cold Night on Azure

**IaC:** `main.bicep` + `modules/*.bicep` (Bicep is Azure's native declarative IaC). `azure.yaml` (repo root) is the azd manifest.
**YAML pipelines:** `infra/azure-pipelines.yml` (Azure DevOps) and `.github/workflows/infra.yml` (GitHub) run what-if on every change and deploy from `main`.

| Module | Creates |
|---|---|
| `monitoring` | Log Analytics workspace, Application Insights |
| `identity` | One user-assigned managed identity (API + job) |
| `data` | Cosmos DB serverless, keyless; containers `memory`, `ledger`, `plans`; data role for the identity |
| `registry` | Container Registry (Basic); the identity may pull |
| `apps` | Container Apps environment, API app (1 replica), scheduled forecast-check job |
| `web` | Static Web App (dashboard + evidence page) |
| `foundry` | Optional: model access for the identity on an existing account |

Deploy: `./scripts/deploy.ps1 -Environment dec2026 -Subscription <id>` (add `-InfraOnly` for resources only). Details: `docs/runbooks/deploy.md`.
Static Web Apps can be refused in some regions per subscription (West Europe was, here): set `STATIC_WEB_APP_LOCATION` (centralus, eastus2, westus2, eastasia).
