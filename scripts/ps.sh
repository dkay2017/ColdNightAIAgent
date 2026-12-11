#!/bin/sh
# Runs a PowerShell script with pwsh if available, otherwise Windows PowerShell. Lets azd hooks work on any machine.
if command -v pwsh >/dev/null 2>&1; then exec pwsh -NoProfile -File "$@"; else exec powershell -NoProfile -ExecutionPolicy Bypass -File "$@"; fi
