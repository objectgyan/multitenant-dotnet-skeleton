using System.Text.RegularExpressions;

namespace Skeleton.AI;

// The deployment client traffic goes to. Region and DeploymentType are what infra declares about
// the deployment it created; anything else is refused at startup, so a Global Standard or
// data-zone deployment, or a region outside the residency boundary, can't be configured by
// mistake. There's no key setting: the service signs in with its managed identity.
//
// The defaults keep data in Canada. Change AllowedRegions to your own residency requirement.
public sealed partial record ModelSettings
{
    public const string Section = "Model";
    public const string RequiredDeploymentType = "Standard";

    public static readonly IReadOnlySet<string> AllowedRegions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "canadaeast", "canadacentral" };

    // Azure OpenAI and Foundry resource hosts. Nothing else, so no other provider can be named.
    private static readonly string[] AzureHosts = [".openai.azure.com", ".cognitiveservices.azure.com", ".services.ai.azure.com"];

    private ModelSettings(Uri endpoint, string deployment, string region)
    {
        Endpoint = endpoint;
        Deployment = deployment;
        Region = region;
    }

    // The resource endpoint, such as https://<resource>.openai.azure.com/.
    public Uri Endpoint { get; }

    public string Deployment { get; }

    public string Region { get; }

    // The OpenAI v1 API on the resource.
    public Uri ApiEndpoint => new(Endpoint, "openai/v1/");

    // Errors name the setting, never its value.
    public static ModelSettings Create(string? endpoint, string? deployment, string? region, string? deploymentType)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || !uri.IsDefaultPort
            || !string.IsNullOrEmpty(uri.UserInfo)
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || !AzureHosts.Any(host => uri.Host.Length > host.Length && uri.Host.EndsWith(host, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"{Section}:Endpoint must be the https root of an Azure OpenAI or Foundry resource.");
        }

        if (deployment is null || !DeploymentName().IsMatch(deployment))
        {
            throw new InvalidOperationException($"{Section}:Deployment must be a deployment name: letters, digits, '.', '_' and '-'.");
        }

        if (region is null || !AllowedRegions.Contains(region))
        {
            throw new InvalidOperationException($"{Section}:Region must be one of {string.Join(", ", AllowedRegions)}: client traffic stays inside the residency boundary.");
        }

        if (!string.Equals(deploymentType, RequiredDeploymentType, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{Section}:DeploymentType must be '{RequiredDeploymentType}'. Global Standard and data-zone deployments can process data outside the region.");
        }

        return new ModelSettings(uri, deployment, region.ToLowerInvariant());
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex DeploymentName();
}
