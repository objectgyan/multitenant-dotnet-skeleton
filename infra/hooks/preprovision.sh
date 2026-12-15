#!/bin/sh
# Checks what the later hooks need before anything is created: the Azure CLI, signed in (azd
# and az keep separate sign-ins), and openssl for generating the session signing key.
set -eu

if ! command -v az >/dev/null 2>&1; then
  echo "The Azure CLI (az) is needed by the postprovision and postdeploy hooks." >&2
  exit 1
fi

if ! az account show --output none 2>/dev/null; then
  echo "The Azure CLI isn't signed in. Run 'az login' (azd auth login doesn't sign it in)." >&2
  exit 1
fi

if ! command -v openssl >/dev/null 2>&1; then
  echo "openssl is needed to generate the session signing key." >&2
  exit 1
fi

echo "Azure CLI signed in to subscription $(az account show --query id --output tsv)."
