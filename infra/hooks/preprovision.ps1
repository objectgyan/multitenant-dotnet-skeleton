# Checks what the later hooks need before anything is created: the Azure CLI, signed in (azd
# and az keep separate sign-ins).
$ErrorActionPreference = 'Stop'

if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    throw 'The Azure CLI (az) is needed by the postprovision and postdeploy hooks.'
}

$subscription = az account show --query id --output tsv 2>$null
if ($LASTEXITCODE -ne 0 -or -not $subscription) {
    throw "The Azure CLI isn't signed in. Run 'az login' (azd auth login doesn't sign it in)."
}

Write-Host "Azure CLI signed in to subscription $subscription."
