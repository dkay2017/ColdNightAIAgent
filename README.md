# Cold Night AI Agent

[![build, test and evaluation gate](https://github.com/dkay2017/ColdNightAIAgent/actions/workflows/deploy.yml/badge.svg)](https://github.com/dkay2017/ColdNightAIAgent/actions/workflows/deploy.yml)

**A winter emergency-shelter command centre.** A freezing-night forecast becomes an approved plan — who to find, which bed, which van, which message — in minutes.
Built for the **Microsoft Agent-a-thon, December 2026** by **Deepak Kumar**, AI Architect · [linkedin.com/in/deepak-k-3294084](https://www.linkedin.com/in/deepak-k-3294084/)

> **AI reasons about wording · code decides · a person approves.** Four of five agents use no AI to decide. The AI only polishes wording, and a verifier rejects any change to a number. Nothing is sent until a named person approves. All people, shelters and street reports are synthetic; the weather is real (Open-Meteo).

**Try it live:** https://agreeable-flower-0adbb6410.5.azurestaticapps.net (choose *Synthetic cold night*, press *Build plan*) · evidence: `/evidence.html`

## Results (measured; reproduce with `./scripts/evidence.ps1`)

| Measure | Result |
|---|---|
| Correct trigger level, 10 scenarios (local and on the deployed Azure system) | 10 / 10 |
| Scenarios with zero rule violations: team vs naive baseline | 10 / 10 vs 1 / 10 |
| 500 random nights (1,000 plans): rule violations, team vs naive | 0 vs 8,212 |
| One general AI prompt (gpt-4.1-mini), zero violations | 1 / 8 scenarios (5 runs: 0–1 of 8, 7–16 violations) |
| Street-report text containing instructions: plan unchanged | 8 / 8 |
| Real model wording, plans 10 s apart | 69 of 69 polished, 0 rejected (about $0.0008 per plan, estimate) |
| Automated tests | 33 / 33 |

## Run it locally (no Azure needed)

```powershell
./scripts/evidence.ps1        # tests + evaluation -> web/evidence/ (read by the evidence page)
./scripts/run-local.ps1       # API + dashboard on http://localhost:5099
```
Demo link: `http://localhost:5099/index.html?autorun=hero&approve=hall&outcome=1`

## Layout

| Folder | What |
|---|---|
| `src/ColdNight.Core` | Models, trigger rule, agents, verifiers, approval gate (pure code) |
| `src/ColdNight.Data` | Open-Meteo client, 10 scenarios, memory + Cosmos stores, Azure OpenAI client |
| `src/ColdNight.App` | API (ASP.NET Core minimal API), Dockerfile, `--watch` mode for the scheduled job |
| `src/ColdNight.Eval` | Evaluation harness: scenarios, baselines, stress, injection, replay, live and model runs |
| `tests/` | xUnit unit and API tests |
| `web/` | Static pages: coordinator dashboard and evidence page |
| `infra/` | Bicep and pipeline YAML: monitoring, identity, Cosmos, Key Vault, registry, Container Apps + job, Static Web App, OpenAI |
| `scripts/` | `evidence`, `run-local`, `deploy`, `smoke-test`, azd hooks |
| `evidence/` | Azure facts, trace, screenshots, evaluation and deployment logs behind the submission |
| `docs/` | Submission document (PDF), technical architecture (PDF), runbooks |

## Deploy to Azure

`./scripts/deploy.ps1 -Environment <name> -Subscription <id> -Location uksouth` — see [docs/runbooks/deploy.md](docs/runbooks/deploy.md).
Security: managed identity everywhere; Cosmos, Application Insights, Azure OpenAI and the registry have key access off; the one string that must exist (the telemetry connection string) is a Key Vault reference. Cheapest paid SKUs, no free tier.

## Not built (named, not hidden)

Real council or charity data · private networking · multi-region failover · real SMS delivery · any contact with people sleeping rough · API authentication (the demo API is open).
Foundry File Search, Content Safety, Evaluations and Routines are not used; the model runs through an Azure OpenAI deployment.
