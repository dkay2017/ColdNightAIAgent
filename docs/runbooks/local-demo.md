# Runbook — run and demo locally

```powershell
./scripts/evidence.ps1      # tests + evaluation; writes web/evidence/*.json
./scripts/run-local.ps1     # http://localhost:5099
./scripts/smoke-test.ps1 -Api http://localhost:5099 -Web http://localhost:5099   # in a second terminal
```

## The 3-minute demo (matches the video)
1. Open the dashboard. Night = **Hero night**, Weather = Synthetic. **Build plan.**
2. Banner: SWEP, low −3 °C, and why. KPIs: 47 people, 31 beds, 30 placed, 17 not placed, 0 violations.
3. Read the **proposal**: open the church hall (+10 beds) houses 10 more people.
4. Show **Who is not placed, and why**: every person has a reason.
5. Show **Outreach** ranking: Ancoats is #1, with the memory sentence.
6. Type a name, click **Approve and open the hall**. Plan is rebuilt, re-checked, messages sent. Show the **ledger**.
7. **Record tonight's outcome.** Build the plan again: the ranking has changed and says why.
8. Switch Weather to **Replay real night (12 Dec 2022)** and build: real Manchester weather gives SWEP.
9. Open **Evidence**: team vs naive baseline, 500 random nights, injection and adversarial checks, tests.

## With the AI wording polish (optional)
```powershell
az login
$env:MODEL__ENDPOINT   = 'https://<account>.openai.azure.com'
$env:MODEL__DEPLOYMENT = '<deployment name>'
./scripts/run-local.ps1      # health shows the model name; messages show source = the model
./scripts/evidence.ps1       # also runs the single-prompt AI comparison
```
If the model fails, the plan still works with plain fact messages. If it changes a number, the verifier rejects it.
