namespace Skeleton.AI.Tests;

// Client traffic only to a Standard (regional) deployment inside the residency boundary, on an
// Azure resource, with no key.
public sealed class ModelSettingsTests
{
    private const string Endpoint = "https://skel-canadaeast.openai.azure.com/";

    [Theory]
    [InlineData("https://skel-canadaeast.openai.azure.com/")]
    [InlineData("https://skel-canadaeast.cognitiveservices.azure.com")]
    [InlineData("https://skel-canadaeast.services.ai.azure.com/")]
    public void A_standard_deployment_on_an_azure_resource_is_accepted(string endpoint)
    {
        var settings = ModelSettings.Create(endpoint, "gpt-4.1-mini", "CanadaEast", "Standard");

        settings.Deployment.ShouldBe("gpt-4.1-mini");
        settings.Region.ShouldBe("canadaeast");
        settings.ApiEndpoint.AbsoluteUri.ShouldEndWith(".azure.com/openai/v1/");
    }

    [Theory]
    [InlineData("eastus")]
    [InlineData("swedencentral")]
    [InlineData("")]
    [InlineData(null)]
    public void A_region_outside_the_boundary_is_refused(string? region) =>
        Should.Throw<InvalidOperationException>(() => ModelSettings.Create(Endpoint, "gpt-4.1-mini", region, "Standard"))
            .Message.ShouldContain("Model:Region");

    [Theory]
    [InlineData("GlobalStandard")]
    [InlineData("DataZoneStandard")]
    [InlineData("GlobalBatch")]
    [InlineData("standard")]
    [InlineData(null)]
    public void Global_and_data_zone_deployments_are_refused(string? type) =>
        Should.Throw<InvalidOperationException>(() => ModelSettings.Create(Endpoint, "gpt-4.1-mini", "canadaeast", type))
            .Message.ShouldContain("Model:DeploymentType");

    [Theory]
    [InlineData("https://api.openai.com/")]
    [InlineData("http://skel-canadaeast.openai.azure.com/")]
    [InlineData("https://skel-canadaeast.openai.azure.com/openai/deployments/x")]
    [InlineData("https://skel-canadaeast.openai.azure.com/?api-key=secret-value")]
    [InlineData("https://user:secret-value@skel-canadaeast.openai.azure.com/")]
    [InlineData("https://skel-canadaeast.openai.azure.com:8443/")]
    [InlineData("https://openai.azure.com/")]
    [InlineData("https://skel.openai.azure.com.example.com/")]
    [InlineData("not a url")]
    [InlineData(null)]
    public void Anything_but_the_root_of_an_azure_resource_is_refused_without_echoing_it(string? endpoint)
    {
        var error = Should.Throw<InvalidOperationException>(() => ModelSettings.Create(endpoint, "gpt-4.1-mini", "canadaeast", "Standard"));

        error.Message.ShouldContain("Model:Endpoint");
        error.Message.ShouldNotContain("secret-value");
    }

    [Theory]
    [InlineData("")]
    [InlineData("gpt 4")]
    [InlineData("../x")]
    [InlineData(null)]
    public void A_malformed_deployment_name_is_refused(string? deployment) =>
        Should.Throw<InvalidOperationException>(() => ModelSettings.Create(Endpoint, deployment, "canadaeast", "Standard"))
            .Message.ShouldContain("Model:Deployment");
}
