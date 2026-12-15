using Skeleton.Core.Tenancy;

namespace Skeleton.AI;

// The platform default token budget per tenant, for tenants whose settings don't set their own.
// It sits well below the shared deployment (50K tokens a minute in infra/modules/model.bicep), so
// a few shops at the default fit inside it. Validated at startup; errors name the setting only.
//
// "ModelBudget": { "DefaultTokensPerMinute": 15000 }
public sealed record ModelBudgetSettings
{
    public const string Section = "ModelBudget";
    public const int StandardTokensPerMinute = 15_000;

    private ModelBudgetSettings(int defaultTokensPerMinute) => DefaultTokensPerMinute = defaultTokensPerMinute;

    public int DefaultTokensPerMinute { get; }

    public static ModelBudgetSettings Default { get; } = new(StandardTokensPerMinute);

    public static ModelBudgetSettings Create(int? defaultTokensPerMinute)
    {
        var tokens = defaultTokensPerMinute ?? StandardTokensPerMinute;
        return TokenBudgetLimits.IsValid(tokens)
            ? new ModelBudgetSettings(tokens)
            : throw new InvalidOperationException(
                $"{Section}:DefaultTokensPerMinute must be {TokenBudgetLimits.MinTokensPerMinute:N0} to {TokenBudgetLimits.MaxTokensPerMinute:N0}.");
    }
}

// Where a tenant's budget comes from: its own settings, or the platform default. Never from the
// request or the model. A tenant with no valid settings gets no model calls (fail closed).
public sealed class TenantBudgetLimits(ITenantProfiles profiles, ModelBudgetSettings settings)
{
    public async ValueTask<int> ForAsync(TenantContext tenant, CancellationToken cancellationToken)
    {
        TenantProfile? profile;
        try
        {
            profile = await profiles.FindAsync(tenant, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new TenantBudgetUnavailableException();
        }

        return profile is null
            ? throw new TenantBudgetUnavailableException()
            : profile.ModelTokensPerMinute ?? settings.DefaultTokensPerMinute;
    }
}
