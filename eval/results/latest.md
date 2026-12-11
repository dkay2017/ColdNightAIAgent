# Cold Night evaluation — 2026-12-10 22:01 UTC
Mode: offline results + real model run. Run took 100.8 s. All people, shelters and street reports are synthetic. Weather in the replay and live rows is real Open-Meteo data.

| Measure | Result |
|---|---|
| Correct trigger level | 10 / 10 |
| Zero rule violations — team | 10 / 10 |
| Zero rule violations — naive baseline | 1 / 10 |
| Priority inversions (team / naive), 10 scenarios | 0 / 34 |
| Stress: 1000 plans on 500 random nights — violations team / naive | 0 / 8212 |
| Stress: priority inversions team / naive | 0 / 5276 |
| Injection: plan unchanged by injected report text | 8 / 8 |
| Adversarial model: messages rejected / leaks | 9 of 9 / 0 |
| Plan time median / p95 / max (ms, 60 runs) | 0.97 / 1.34 / 2.48 |
| Real-night replay 2022-12-12 | Swep, low -1.1 C, 8 h at or below 0 C, 4 night(s) in a row |
| Live forecast now | None, low 3.7 C |
| Single-prompt AI baseline | 1 of 8 scenarios with zero bed-rule violations; 13 violations in total |
| Real model (azure-openai:gpt-4.1-mini): 8 plans, 69 messages | 69 polished by the model, 0 rejected by the verifier, 0 used the plain fact message, 6228+2386 tokens, est. $0.000789 per plan (Estimate), 0 violations |

## Scenarios
| Id | Expected | Got | OK | Team placed/unmatched/violations | Naive placed/unmatched/violations/inversions |
|---|---|---|---|---|---|
| hero | Swep | Swep | yes | 30/17/0 | 31/16/8/3 |
| mild | None | None | yes | 0/0/0 | 0/0/0/0 |
| watch | Watch | Watch | yes | 31/16/0 | 31/16/7/3 |
| severe | Severe | Severe | yes | 31/16/0 | 31/16/5/2 |
| surge | Swep | Swep | yes | 31/49/0 | 31/49/6/10 |
| pets | Swep | Swep | yes | 31/16/0 | 31/16/12/3 |
| accessible | Swep | Swep | yes | 31/16/0 | 31/16/8/4 |
| noreports | Swep | Swep | yes | 31/16/0 | 31/16/6/2 |
| twonight | Watch | Watch | yes | 31/16/0 | 31/16/7/2 |
| noforecast | Watch | Watch | yes | 31/16/0 | 31/16/8/5 |

## Learning
Ancoats rank before memory 3, after 1 (score 3.18 to 4.6). Ancoats: found 24 vs 16 reported over 4 nights, so expected people are scaled x1.44.

## Hero night
Placed 30 of 47 with 31 beds. Open Central Church Hall (10 beds): houses 10 more people, including 0 with a health risk; 7 would still need outreach and kit.
With the hall: 40 placed, 7 unmatched, 0 health-flag unmatched.
