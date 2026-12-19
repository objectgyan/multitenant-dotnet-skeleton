#!/bin/sh
# Runs the migrate job with the API image azd just deployed: creates the API's and the worker's
# Postgres roles, migrates as the owner, and grants both table access. Fails the deploy if it
# fails. On the very first deploy the API and the worker restart until this has created their roles.
set -eu

group="${AZURE_RESOURCE_GROUP:?run azd provision first}"
job="${MIGRATE_JOB_NAME:?run azd provision first}"
app="${API_APP_NAME:?run azd provision first}"

image=$(az containerapp show --resource-group "$group" --name "$app" --query 'properties.template.containers[0].image' --output tsv)
az containerapp job update --resource-group "$group" --name "$job" --image "$image" --output none

execution=$(az containerapp job start --resource-group "$group" --name "$job" --query name --output tsv)
echo "Migrating ($execution)..."

status=""
waited=0
while [ "$waited" -lt 900 ]; do
  sleep 10
  waited=$((waited + 10))
  status=$(az containerapp job execution show --resource-group "$group" --name "$job" --job-execution-name "$execution" --query properties.status --output tsv)
  case "$status" in
    Running|Processing|"") ;;
    *) break ;;
  esac
done

if [ "$status" != "Succeeded" ]; then
  echo "The migrate job ended as '$status'. Its logs are in Log Analytics (ContainerAppConsoleLogs_CL, job $job, execution $execution)." >&2
  exit 1
fi

echo "Migrated."
