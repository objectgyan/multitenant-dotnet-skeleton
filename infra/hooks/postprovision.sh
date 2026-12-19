#!/bin/sh
# Seeds the platform secrets in the platform Key Vault, once: the session signing key and the
# export link signing key ("k1" each, 32 random bytes, base64) and their current key IDs. Values go through a private temporary file, never
# a command line, and existing secrets are left alone; rotating a key is a deliberate step
# (infra/README.md).
set -eu

vault="${PLATFORM_KEY_VAULT_NAME:?PLATFORM_KEY_VAULT_NAME is missing; run azd provision first.}"

# A new role assignment can take a few minutes to apply, so the first read is retried.
has_secret() {
  attempt=1
  while [ "$attempt" -le 20 ]; do
    if found=$(az keyvault secret list --vault-name "$vault" --query "[?name=='$1'] | length(@)" --output tsv 2>/dev/null); then
      [ "$found" -gt 0 ]
      return
    fi
    echo "Waiting for access to $vault ($attempt/20)..."
    sleep 15
    attempt=$((attempt + 1))
  done
  echo "No access to Key Vault $vault. The person running azd needs 'Key Vault Secrets Officer' on it (set AZURE_PRINCIPAL_ID)." >&2
  exit 1
}

set_once() {
  if has_secret "$1"; then
    echo "$1 already set"
    return
  fi

  umask 077
  file=$(mktemp)
  trap 'rm -f "$file"' EXIT
  printf '%s' "$2" > "$file"
  az keyvault secret set --vault-name "$vault" --name "$1" --file "$file" --encoding utf-8 --output none
  rm -f "$file"
  trap - EXIT
  echo "$1 set"
}

set_once 'platform--SessionTokens--Keys--k1' "$(openssl rand -base64 32)"
set_once 'platform--SessionTokens--CurrentKeyId' 'k1'
set_once 'platform--ExportLinks--Keys--k1' "$(openssl rand -base64 32)"
set_once 'platform--ExportLinks--CurrentKeyId' 'k1'
