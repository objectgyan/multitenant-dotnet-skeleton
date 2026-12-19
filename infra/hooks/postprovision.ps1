# Seeds the platform secrets in the platform Key Vault, once: the session signing key and the
# export link signing key ("k1" each, 32 random bytes, base64) and their current key IDs. Values go through a temporary file, never a
# command line, and existing secrets are left alone; rotating a key is a deliberate step
# (infra/README.md).
$ErrorActionPreference = 'Stop'

$vault = $env:PLATFORM_KEY_VAULT_NAME
if (-not $vault) { throw 'PLATFORM_KEY_VAULT_NAME is missing; run azd provision first.' }

function New-Key { [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }

# A new role assignment can take a few minutes to apply, so the first read is retried.
function Test-Secret([string] $name) {
    for ($attempt = 1; $attempt -le 20; $attempt++) {
        $found = az keyvault secret list --vault-name $vault --query "[?name=='$name'] | length(@)" --output tsv 2>$null
        if ($LASTEXITCODE -eq 0) { return [int]$found -gt 0 }
        Write-Host "Waiting for access to $vault ($attempt/20)..."
        Start-Sleep -Seconds 15
    }
    throw "No access to Key Vault $vault. The person running azd needs 'Key Vault Secrets Officer' on it (set AZURE_PRINCIPAL_ID)."
}

function Set-SecretOnce([string] $name, [scriptblock] $value) {
    if (Test-Secret $name) {
        Write-Host "$name already set"
        return
    }

    $file = New-TemporaryFile
    try {
        [IO.File]::WriteAllText($file.FullName, (& $value))
        az keyvault secret set --vault-name $vault --name $name --file $file.FullName --encoding utf-8 --output none
        if ($LASTEXITCODE -ne 0) { throw "Couldn't set $name." }
        Write-Host "$name set"
    }
    finally {
        Remove-Item $file.FullName -Force
    }
}

Set-SecretOnce 'platform--SessionTokens--Keys--k1' { New-Key }
Set-SecretOnce 'platform--SessionTokens--CurrentKeyId' { 'k1' }
Set-SecretOnce 'platform--ExportLinks--Keys--k1' { New-Key }
Set-SecretOnce 'platform--ExportLinks--CurrentKeyId' { 'k1' }
