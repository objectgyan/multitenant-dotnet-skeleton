# Runs the migrate job with the API image azd just deployed: creates the API's and the worker's
# Postgres roles, migrates as the owner, and grants both table access. Fails the deploy if it
# fails. On the very first deploy the API and the worker restart until this has created their roles.
$ErrorActionPreference = 'Stop'

$group = $env:AZURE_RESOURCE_GROUP
$job = $env:MIGRATE_JOB_NAME
$app = $env:API_APP_NAME
if (-not ($group -and $job -and $app)) { throw 'AZURE_RESOURCE_GROUP, MIGRATE_JOB_NAME and API_APP_NAME are needed; run azd provision first.' }

$image = az containerapp show --resource-group $group --name $app --query 'properties.template.containers[0].image' --output tsv
if ($LASTEXITCODE -ne 0 -or -not $image) { throw "Couldn't read the API's image." }

az containerapp job update --resource-group $group --name $job --image $image --output none
if ($LASTEXITCODE -ne 0) { throw "Couldn't point the migrate job at $image." }

$execution = az containerapp job start --resource-group $group --name $job --query name --output tsv
if ($LASTEXITCODE -ne 0 -or -not $execution) { throw "Couldn't start the migrate job." }
Write-Host "Migrating ($execution)..."

$deadline = (Get-Date).AddMinutes(15)
do {
    Start-Sleep -Seconds 10
    $status = az containerapp job execution show --resource-group $group --name $job --job-execution-name $execution --query properties.status --output tsv
} while ($status -in @('Running', 'Processing', '') -and (Get-Date) -lt $deadline)

if ($status -ne 'Succeeded') {
    throw "The migrate job ended as '$status'. Its logs are in Log Analytics (ContainerAppConsoleLogs_CL, job $job, execution $execution)."
}

Write-Host 'Migrated.'
