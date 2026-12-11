# Live evaluation against the deployed API — 2026-12-10 21:17 UTC
https://ca-coldnight-api-6cwadiwfmzcow.orangesky-ea14914f.uksouth.azurecontainerapps.io
Model: azure-openai:gpt-4.1-mini · Store: cosmos

Correct trigger level 10/10 · zero rule violations 10/10

| Scenario | Expected | Got | Placed | Not placed | Violations | Server ms | Round trip ms | AI calls | Rejected | Tokens in/out | Msg source |
|---|---|---|---|---|---|---|---|---|---|---|---|
| hero | Swep | Swep | 30 | 17 | 0 | 1735.67 | 1889 | 9 | 0 | 813/317 | azure-openai:gpt-4.1-mini |
| mild | None | None | 0 | 0 | 0 | 2.15 | 50 | 0 | 0 | 0/0 |  |
| watch | Watch | Watch | 31 | 16 | 0 | 1530.86 | 1603 | 9 | 0 | 814/309 | azure-openai:gpt-4.1-mini |
| severe | Severe | Severe | 31 | 16 | 0 | 1470.32 | 1560 | 9 | 0 | 812/299 | azure-openai:gpt-4.1-mini |
| surge | Swep | Swep | 31 | 49 | 0 | 4449.5 | 4544 | 9 | 0 | 813/313 | azure-openai:gpt-4.1-mini |
| pets | Swep | Swep | 31 | 16 | 0 | 8060.88 | 8104 | 5 | 0 | 458/182 | azure-openai:gpt-4.1-mini,template |
| accessible | Swep | Swep | 31 | 16 | 0 | 8029.92 | 8149 | 6 | 0 | 546/212 | azure-openai:gpt-4.1-mini,template |
| noreports | Swep | Swep | 31 | 16 | 0 | 8056.07 | 8131 | 7 | 0 | 602/222 | azure-openai:gpt-4.1-mini,template |
| twonight | Watch | Watch | 31 | 16 | 0 | 8025.83 | 8146 | 7 | 0 | 635/249 | azure-openai:gpt-4.1-mini,template |
| noforecast | Watch | Watch | 31 | 16 | 0 | 8051.19 | 8109 | 7 | 1 | 634/244 | template,azure-openai:gpt-4.1-mini |

Hero flow: approval without a name refused = True; placed 30 → 40 after the hall; status Approved; outcome recorded = True; ledger entries 26; memory areas 8.
