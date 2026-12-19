"""Checks the compiled template for the rules the infra must never break.

    az bicep build --file infra/main.bicep --outfile main.json
    python3 infra/tests/check_template.py main.json

The model runs only as a Standard (regional) deployment in an allowed region; no keys,
passwords or shared-key access anywhere (every service is reached with Entra ID); least
privilege (no broad roles); the API, the worker and the migrate job get exactly the settings
the app reads; and the worker has no ingress and never the owner's connection. Python 3 standard library only. Exits 1 listing every breach.
"""

import json
import sys

# Regions the model may run in. Widen this together with modelLocation in main.bicep and the
# location parameter of modules/model.bicep.
ALLOWED_MODEL_REGIONS = {"canadaeast"}

# Regions everything else may run in. Widen this together with location in main.bicep.
ALLOWED_APP_REGIONS = {"canadacentral", "canadaeast"}

# Owner, Contributor and User Access Administrator: never given to a workload or a person here.
BROAD_ROLES = {
    "8e3af657-a8ff-443c-a75c-2fe8c4bcb635",
    "b24988ac-6180-42a0-ab88-20f7382dd24c",
    "18d7d88d-eb35-4b5f-ac8a-ec7a2c3b3d0b",
}

# Text that would mean a credential is fetched or written into the template.
FORBIDDEN_TEXT = [
    "listKeys(",
    "listCredentials(",
    "listSecrets(",
    "listConnectionStrings(",
    "AccountKey=",
    "SharedAccessKey=",
    "Password=",
    "administratorLoginPassword",
]

# Settings the API container must have. A value means it must be exactly that literal;
# None means it must be set (its value is an expression resolved at deployment).
API_SETTINGS = {
    "AZURE_CLIENT_ID": None,
    "ConnectionStrings__Skeleton": None,
    "Postgres__EntraAuthentication": "true",
    "KeyVault__PlatformUri": None,
    "KeyVault__Uri": None,
    "Storage__ServiceUri": None,
    "Model__Endpoint": None,
    "Model__Deployment": None,
    "Model__Region": None,
    "Model__DeploymentType": None,
    "APPLICATIONINSIGHTS_CONNECTION_STRING": None,
    "ForwardedHeaders__Enabled": "true",
    "Links__BaseUrl": None,
    "ASPNETCORE_ENVIRONMENT": "Production",
}

WORKER_SETTINGS = {
    "AZURE_CLIENT_ID": None,
    "ConnectionStrings__Skeleton": None,
    "Postgres__EntraAuthentication": "true",
    "Storage__ServiceUri": None,
    "APPLICATIONINSIGHTS_CONNECTION_STRING": None,
    "DOTNET_ENVIRONMENT": "Production",
}

# What a background job must never hold: the owner's connection, the model, or any Key Vault
# (it signs nothing, and tenant secrets are the API's).
WORKER_FORBIDDEN = {"ConnectionStrings__SkeletonMigrations", "Postgres__AppRoles", "Model__Endpoint", "KeyVault__Uri", "KeyVault__PlatformUri"}

MIGRATE_SETTINGS = {
    "AZURE_CLIENT_ID": None,
    "ConnectionStrings__SkeletonMigrations": None,
    "Postgres__EntraAuthentication": "true",
    "Postgres__AppRoles": None,
    "ASPNETCORE_ENVIRONMENT": "Production",
}

KEY_VAULT_TYPE = "Microsoft.KeyVault/vaults"

CONNECTION_STRINGS = {"ConnectionStrings__Skeleton", "ConnectionStrings__SkeletonMigrations"}


def resources(template):
    """Every resource with the template that declares it, including those in modules."""
    entries = template.get("resources", [])
    if isinstance(entries, dict):  # symbolic-name templates
        entries = entries.values()
    for resource in entries:
        yield resource, template
        nested = resource.get("properties", {}).get("template")
        if resource.get("type") == "Microsoft.Resources/deployments" and nested:
            yield from resources(nested)


def allowed_values(template, expression):
    """The allowedValues of the parameter an expression like [parameters('x')] names, else None."""
    prefix, suffix = "[parameters('", "')]"
    if not (isinstance(expression, str) and expression.startswith(prefix) and expression.endswith(suffix)):
        return None
    name = expression[len(prefix):-len(suffix)]
    return template.get("parameters", {}).get(name, {}).get("allowedValues")


def main(path):
    with open(path, encoding="utf-8") as file:
        text = file.read()
    template = json.loads(text)
    problems = []

    def expect(condition, message):
        if not condition:
            problems.append(message)

    def regions_ok(values, allowed):
        return bool(values) and set(values) <= allowed

    parameters = template["parameters"]
    expect(
        regions_ok(parameters["modelLocation"].get("allowedValues"), ALLOWED_MODEL_REGIONS),
        f"modelLocation must allow only {sorted(ALLOWED_MODEL_REGIONS)}",
    )
    expect(
        regions_ok(parameters["location"].get("allowedValues"), ALLOWED_APP_REGIONS),
        f"location must allow only {sorted(ALLOWED_APP_REGIONS)}",
    )

    for needle in FORBIDDEN_TEXT:
        expect(needle not in text, f"template contains '{needle}'")

    def check_settings(label, container, required):
        env = container.get("env", [])
        values = {variable.get("name"): variable.get("value") for variable in env}
        for name, expected in required.items():
            if name not in values:
                problems.append(f"{label}: missing setting {name}")
            elif expected is not None:
                expect(values[name] == expected, f"{label}: {name} must be '{expected}'")
            else:
                expect(bool(values[name]), f"{label}: {name} must have a value")
        for name in CONNECTION_STRINGS & values.keys():
            value = values[name] or ""
            expect("Ssl Mode=Require" in value, f"{label}: {name} must use Ssl Mode=Require")
            expect("Username=" in value, f"{label}: {name} must name the identity's Postgres role")
            expect("password" not in value.lower(), f"{label}: {name} must not hold a password")

    seen = set()
    api_found = worker_found = migrate_found = False
    for resource, owner in resources(template):
        kind = resource.get("type", "")
        props = resource.get("properties", {})
        seen.add(kind)
        if not isinstance(props, dict):
            problems.append(f"{kind}: properties must be written out, not computed, so they can be checked")
            continue

        if kind == "Microsoft.CognitiveServices/accounts/deployments":
            expect(resource.get("sku", {}).get("name") == "Standard", "model deployments must be Standard (no Global or data zone)")
        elif kind == "Microsoft.CognitiveServices/accounts":
            expect(props.get("disableLocalAuth") is True, "the AI Services account must have local (key) auth disabled")
            expect(
                regions_ok(allowed_values(owner, resource.get("location")), ALLOWED_MODEL_REGIONS),
                f"the AI Services account's location must be a parameter allowing only {sorted(ALLOWED_MODEL_REGIONS)}",
            )
        elif kind == "Microsoft.DBforPostgreSQL/flexibleServers":
            auth = props.get("authConfig", {})
            expect(auth.get("passwordAuth") == "Disabled", "Postgres must not allow passwords")
            expect(auth.get("activeDirectoryAuth") == "Enabled", "Postgres must use Entra ID")
            expect(props.get("network", {}).get("publicNetworkAccess") == "Disabled", "Postgres must have no public access")
        elif kind == "Microsoft.Storage/storageAccounts":
            expect(props.get("allowSharedKeyAccess") is False, "Storage must not allow shared keys")
            expect(props.get("allowBlobPublicAccess") is False, "Storage must not allow public blobs")
        elif kind == "Microsoft.KeyVault/vaults":
            expect(props.get("enableRbacAuthorization") is True, "Key Vault must use RBAC")
            expect(props.get("enablePurgeProtection") is True, "Key Vault must have purge protection")
        elif kind == "Microsoft.ContainerRegistry/registries":
            expect(props.get("adminUserEnabled") is False, "the registry must not have an admin user")
        elif kind == "Microsoft.Insights/components":
            expect(props.get("DisableLocalAuth") is True, "Application Insights must have local auth disabled")
        elif kind == "Microsoft.OperationalInsights/workspaces":
            expect(props.get("features", {}).get("disableLocalAuth") is True, "Log Analytics must have local auth disabled")
        elif kind == "Microsoft.Authorization/roleAssignments":
            role = props.get("roleDefinitionId", "")
            expect(not any(broad in role for broad in BROAD_ROLES), f"broad role assigned: {role}")
            # No Key Vault role for the worker, on either vault.
            expect(
                not (KEY_VAULT_TYPE in str(resource.get("scope", "")) and "worker" in str(props.get("principalId", ""))),
                "the worker must have no Key Vault role",
            )
        elif kind in ("Microsoft.App/containerApps", "Microsoft.App/jobs"):
            configuration = props.get("configuration", {})
            expect(not configuration.get("secrets"), f"{resource.get('name')}: no Container Apps secrets; use the managed identity")
            for container in props.get("template", {}).get("containers", []):
                for variable in container.get("env", []):
                    name = variable.get("name", "")
                    expect("secretRef" not in variable, f"{name}: app settings hold no secrets; use the managed identity")
                    # Signing keys live in the platform vault, never in app settings.
                    expect(not name.startswith("SessionTokens__"), f"{name}: session signing keys come from the platform Key Vault")
                    expect(not name.startswith("ExportLinks__"), f"{name}: export link keys come from the platform Key Vault")

                if kind == "Microsoft.App/containerApps" and container.get("name") == "api":
                    api_found = True
                    check_settings("API", container, API_SETTINGS)
                    ingress = configuration.get("ingress", {})
                    expect(ingress.get("external") is True, "API: ingress must be external")
                    expect(ingress.get("targetPort") == 8080, "API: ingress target port must be 8080")
                    expect(ingress.get("allowInsecure") is False, "API: ingress must not allow plain HTTP")
                    probes = container.get("probes", [])
                    expect(
                        bool(probes) and all(probe.get("httpGet", {}).get("path") == "/healthz" for probe in probes),
                        "API: health probes must use /healthz",
                    )
                elif kind == "Microsoft.App/containerApps" and container.get("name") == "worker":
                    worker_found = True
                    check_settings("worker", container, WORKER_SETTINGS)
                    names = {variable.get("name") for variable in container.get("env", [])}
                    for name in sorted(WORKER_FORBIDDEN & names):
                        problems.append(f"worker: must not have {name}")
                    expect(not configuration.get("ingress"), "worker: must have no ingress")
                elif kind == "Microsoft.App/jobs" and container.get("name") == "migrate":
                    migrate_found = True
                    check_settings("migrate job", container, MIGRATE_SETTINGS)
                    expect(container.get("args") == ["migrate"], "migrate job: args must be ['migrate']")
                    expect(configuration.get("triggerType") == "Manual", "migrate job: trigger must be Manual")

    for required in [
        "Microsoft.CognitiveServices/accounts",
        "Microsoft.CognitiveServices/accounts/deployments",
        "Microsoft.DBforPostgreSQL/flexibleServers",
        "Microsoft.Storage/storageAccounts",
        "Microsoft.KeyVault/vaults",
        "Microsoft.App/containerApps",
        "Microsoft.App/jobs",
    ]:
        expect(required in seen, f"no {required} found; the checks above didn't run")
    expect(api_found, "no container app with an 'api' container found")
    expect(worker_found, "no container app with a 'worker' container found")
    expect(migrate_found, "no job with a 'migrate' container found")

    for problem in problems:
        print(f"FAIL: {problem}")
    print(f"{len(problems)} problem(s) in {len(seen)} resource types.")
    return 1 if problems else 0


if __name__ == "__main__":
    if len(sys.argv) != 2:
        print("usage: check_template.py <compiled main.json>", file=sys.stderr)
        sys.exit(2)
    sys.exit(main(sys.argv[1]))
