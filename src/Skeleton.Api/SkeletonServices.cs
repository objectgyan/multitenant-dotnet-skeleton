using Azure.Identity;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Skeleton.AI;
using Skeleton.Api.Chat;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure;
using Skeleton.Infrastructure.Data;
using Skeleton.Infrastructure.Security;
using Skeleton.Infrastructure.Storage;
using Skeleton.Infrastructure.Tenancy;

namespace Skeleton.Api;

public static class SkeletonServices
{
    public const string DatabaseConnection = "Skeleton";
    public const string MigrationsConnection = "SkeletonMigrations";
    public const string SigningKeysSection = "SessionTokens";

    public static IServiceCollection AddSkeleton(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<TenantContextHolder>();

        // The request's tenant. Resolving it before the entry or session check has run throws.
        services.AddScoped(provider => provider.GetRequiredService<TenantContextHolder>().Current);

        // Localhost origins work only in Development.
        services.TryAddSingleton(environment.IsDevelopment() ? OriginPolicy.Development : OriginPolicy.Production);
        services.AddSingleton(provider => new TenantResolver(provider.GetRequiredService<ITenantDirectory>(), provider.GetRequiredService<OriginPolicy>()));
        services.AddSingleton(_ => SigningKeys(configuration, environment));
        services.AddSingleton<SessionTokenService>();

        // Tenants, sessions and transcripts live in Postgres, reached as the app's own role (never a
        // superuser, so row-level security applies; in Azure, the managed identity with no password).
        if (PostgresSettings.From(configuration, DatabaseConnection, environment.IsDevelopment()) is { } postgres)
        {
            services.AddSkeletonPostgres(postgres);
        }

        AddTenantStores(services, configuration);
        AddModel(services, configuration, environment);

        services.TryAddSingleton<ITenantProfiles, CachedTenantProfiles>();
        services.AddSingleton<ChatConversation>();
        services.AddChatRequestLimits(configuration);
        services.AddCors(cors => cors.AddPolicy(ChatSessionEndpoints.CorsPolicy, policy => policy
            .AllowAnyOrigin()
            .WithMethods(HttpMethods.Get, HttpMethods.Post)
            .WithHeaders("Authorization", "Content-Type")
            .SetPreflightMaxAge(TimeSpan.FromMinutes(10))));

        // Behind Azure Container Apps ingress the client's address arrives in X-Forwarded-For. Only
        // trusted when "ForwardedHeaders:Enabled" is on, which the deployment sets: the app can't
        // be reached except through the proxy there. Only the nearest hop is taken.
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
            options.ForwardLimit = 1;
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
        });
        return services;
    }

    // Files, secrets and the cache, all keyed by the TenantContext. Blob storage and Key Vault are
    // registered when configured: a connection string locally (Azurite), the service URI with
    // managed identity in Azure.
    private static void AddTenantStores(IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.TryAddSingleton<ITenantCache, MemoryTenantCache>();

        if (configuration["Storage:ConnectionString"] is { Length: > 0 } storageConnection)
        {
            services.TryAddSingleton<ITenantFileStore>(new BlobTenantFileStore(new BlobServiceClient(storageConnection)));
        }
        else if (configuration["Storage:ServiceUri"] is { Length: > 0 } storageUri)
        {
            services.TryAddSingleton<ITenantFileStore>(new BlobTenantFileStore(new BlobServiceClient(new Uri(storageUri), new DefaultAzureCredential())));
        }

        if (configuration["KeyVault:Uri"] is { Length: > 0 } vaultUri)
        {
            services.TryAddSingleton<ITenantSecrets>(new KeyVaultTenantSecrets(new SecretClient(new Uri(vaultUri), new DefaultAzureCredential())));
        }
    }

    // The model behind every turn. With a "Model" section, the Azure OpenAI deployment through
    // IChatClient, signed in with DefaultAzureCredential: the managed identity in Azure, your az
    // login locally. Without one, Development uses the keyword stand-in and other environments
    // refuse to start.
    //
    // "Model": { "Endpoint": "https://<resource>.openai.azure.com/", "Deployment": "gpt-4.1-mini",
    //            "Region": "canadaeast", "DeploymentType": "Standard" }
    //
    // Every tenant's calls go through its token budget (README checkpoint 11): its own
    // modelBudget setting, or "ModelBudget": { "DefaultTokensPerMinute": 15000 }.
    private static void AddModel(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.TryAddSingleton(_ => ModelBudgetSettings.Create(configuration.GetValue<int?>($"{ModelBudgetSettings.Section}:DefaultTokensPerMinute")));
        services.TryAddSingleton(provider =>
            new TenantBudgetLimits(provider.GetRequiredService<ITenantProfiles>(), provider.GetRequiredService<ModelBudgetSettings>()));

        var section = configuration.GetSection(ModelSettings.Section);
        if (section["Endpoint"] is { Length: > 0 } endpoint)
        {
            var settings = ModelSettings.Create(endpoint, section["Deployment"], section["Region"], section["DeploymentType"]);
            services.TryAddSingleton(provider => ModelClients.CreateAzure(settings, new DefaultAzureCredential(), provider.GetRequiredService<ILoggerFactory>()));
            services.TryAddSingleton<ITurnAnalyzerFactory>(BudgetedAnalyzers);
        }
        else if (environment.IsDevelopment())
        {
            services.TryAddSingleton<ITurnAnalyzer, KeywordTurnAnalyzer>();
        }

        // A single analyzer for every tenant: the keyword stand-in, or a scripted fake in tests.
        services.TryAddSingleton<ITurnAnalyzerFactory>(provider => new SharedTurnAnalyzer(
            provider.GetService<ITurnAnalyzer>()
                ?? throw new InvalidOperationException("No turn analyzer is configured. Outside Development the \"Model\" section is required.")));
    }

    // The per-tenant model pipeline over whichever IChatClient is registered (the deployment, or a
    // scripted fake in the tests), with each tenant's token budget.
    public static ChatTurnAnalyzers BudgetedAnalyzers(IServiceProvider provider) => new(
        provider.GetRequiredService<IChatClient>(),
        provider.GetRequiredService<ITenantTokenBudget>(),
        provider.GetRequiredService<TenantBudgetLimits>(),
        provider.GetRequiredService<ILoggerFactory>(),
        provider.GetRequiredService<TimeProvider>());

    // Fails startup rather than the first request when something is missing.
    public static void EnsureConfigured(this IServiceProvider services)
    {
        _ = services.GetRequiredService<ModelBudgetSettings>();
        _ = services.GetService<SkeletonDbContextFactory>()
            ?? throw new InvalidOperationException($"ConnectionStrings:{DatabaseConnection} must be configured (docker compose locally; Entra ID in Azure).");
        _ = services.GetRequiredService<SessionSigningKeys>();
        _ = services.GetRequiredService<ITurnAnalyzerFactory>();
    }

    // Fails startup when the Postgres connection uses a role that row-level security wouldn't
    // apply to. Run after any Development migration, since the check reads the tables' owners.
    public static Task EnsureRowLevelSecurityAppliesAsync(this IServiceProvider services, CancellationToken cancellationToken) =>
        services.GetRequiredService<SkeletonDbContextFactory>().EnsureRowLevelSecurityAppliesAsync(cancellationToken);

    // Development only: applies migrations as the database owner, then seeds the two fictional
    // shops through the settings store (as each tenant, so row-level security applies).
    public static async Task PrepareDevelopmentDatabaseAsync(this IServiceProvider services, IConfiguration configuration, CancellationToken cancellationToken)
    {
        if (PostgresSettings.From(configuration, MigrationsConnection, isDevelopment: true) is not { } owner)
        {
            return;
        }

        var appRole = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString(DatabaseConnection)).Username
            ?? throw new InvalidOperationException($"ConnectionStrings:{DatabaseConnection} must name the app role.");
        await DatabaseMigrator.MigrateAsync(owner, [appRole], cancellationToken);

        var store = services.GetRequiredService<TenantSettingsStore>();
        foreach (var settings in DevelopmentTenants.All)
        {
            await store.SaveIfChangedAsync(new TenantContext(TenantId.Parse(settings.TenantId)), settings, "development seed", cancellationToken);
        }
    }

    // "SessionTokens": { "CurrentKeyId": "...", "Keys": { "<id>": "<base64, 32+ bytes>" } }, from
    // Key Vault in Azure and user-secrets locally. Development without keys gets a random key for
    // the life of the process.
    private static SessionSigningKeys SigningKeys(IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection(SigningKeysSection);
        var current = section["CurrentKeyId"];
        var keys = section.GetSection("Keys").GetChildren().ToDictionary(key => key.Key, key => Convert.FromBase64String(key.Value ?? ""));

        if (string.IsNullOrEmpty(current) || keys.Count == 0)
        {
            return environment.IsDevelopment()
                ? SessionSigningKeys.Ephemeral()
                : throw new InvalidOperationException($"{SigningKeysSection}:CurrentKeyId and {SigningKeysSection}:Keys must be configured (Key Vault in Azure, user-secrets locally).");
        }

        return new SessionSigningKeys(current, keys);
    }
}
