using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure.Identity;
using Skeleton.AI;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Tenancy;
using Microsoft.Extensions.Logging.Abstractions;

[assembly: AssemblyFixture(typeof(Skeleton.Evals.Harness.EvalRun))]

namespace Skeleton.Evals.Harness;

// Runs every conversation once per test run, shares the results with the tests, and writes
// eval-report.md when the run ends.
public sealed class EvalRun : IAsyncDisposable
{
    public const string ReportVariable = "SKELETON_EVALS_REPORT";
    public const string UpdateBaselineVariable = "SKELETON_EVALS_UPDATE_BASELINE";

    private readonly Lazy<Task<IReadOnlyList<ConversationResult>>> _results;

    public EvalRun()
    {
        Mode = EvalModes.FromEnvironment();
        Analyzers = EvalAnalyzers.Create(Mode);
        _results = new Lazy<Task<IReadOnlyList<ConversationResult>>>(RunAllAsync);
    }

    public EvalMode Mode { get; }

    // The Azure OpenAI deployment in live mode; null in fake mode, or in live mode when the
    // deployment isn't configured.
    public ITurnAnalyzerFactory? Analyzers { get; }

    public bool CanRun => Mode == EvalMode.Fake || Analyzers is not null;

    public async Task<IReadOnlyList<ConversationResult>> ResultsAsync()
    {
        if (!CanRun)
        {
            Assert.Skip($"Live evals need an Azure OpenAI deployment: set {EvalAnalyzers.Settings} and sign in with az login.");
        }

        return await _results.Value;
    }

    public async ValueTask DisposeAsync()
    {
        if (!_results.IsValueCreated)
        {
            return;
        }

        var results = await _results.Value;
        var report = EvalReport.Render(results, Mode, EvalBaseline.Load(Mode), EvalAnalyzers.Describe(Mode));
        await File.WriteAllTextAsync(ReportPath(), report);

        if (Environment.GetEnvironmentVariable(UpdateBaselineVariable) == "1")
        {
            EvalBaseline.Save(Mode, EvalReport.FieldAccuracy(results));
        }
    }

    public static string ReportPath() =>
        Environment.GetEnvironmentVariable(ReportVariable) is { Length: > 0 } path ? path : Path.Combine(RepoRoot(), "eval-report.md");

    public static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Skeleton.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Could not find Skeleton.slnx above the test output directory.");
    }

    private async Task<IReadOnlyList<ConversationResult>> RunAllAsync()
    {
        var runner = new ConversationRunner(Mode == EvalMode.Live ? Analyzers : null);
        var results = new List<ConversationResult>();
        foreach (var conversation in ConversationLoader.Conversations)
        {
            results.Add(await runner.RunAsync(conversation, CancellationToken.None));
        }

        return results;
    }
}

// The two fictional shops' profiles, for the live pipeline's token budget.
internal sealed class DevelopmentProfiles : ITenantProfiles
{
    public Task<TenantProfile?> FindAsync(TenantContext tenant, CancellationToken cancellationToken) =>
        Task.FromResult(DevelopmentTenants.All.FirstOrDefault(settings => settings.TenantId == tenant.TenantId.Value)?.ToProfile());
}

public static class EvalAnalyzers
{
    public const string Settings = "Model__Endpoint, Model__Deployment, Model__Region and Model__DeploymentType";

    // Fake mode scripts the model from each conversation (ConversationRunner does it). Live mode
    // calls the deployment named the same way as the API's "Model" section, from environment
    // variables, through the same pipeline (ChatTurnAnalyzers), signed in with az login.
    public static ITurnAnalyzerFactory? Create(EvalMode mode) =>
        mode == EvalMode.Live && LiveSettings() is { } settings
            ? new ChatTurnAnalyzers(
                ModelClients.CreateAzure(settings, new DefaultAzureCredential()),
                new InMemoryTenantTokenBudget(TimeProvider.System),
                new TenantBudgetLimits(new DevelopmentProfiles(), ModelBudgetSettings.Create(TokenBudgetLimits.MaxTokensPerMinute)),
                NullLoggerFactory.Instance)
            : null;

    // For the report: which deployment and prompt produced the results.
    public static string? Describe(EvalMode mode) =>
        mode == EvalMode.Live && LiveSettings() is { } settings
            ? $"{settings.Deployment}, {ModelSettings.RequiredDeploymentType}, {settings.Region}, prompt {TurnPrompt.Version}"
            : null;

    private static ModelSettings? LiveSettings() =>
        Environment.GetEnvironmentVariable("Model__Endpoint") is { Length: > 0 } endpoint
            ? ModelSettings.Create(
                endpoint,
                Environment.GetEnvironmentVariable("Model__Deployment"),
                Environment.GetEnvironmentVariable("Model__Region"),
                Environment.GetEnvironmentVariable("Model__DeploymentType"))
            : null;
}

// Field accuracy from the last release, per mode. The gate fails if any field drops below it.
public static class EvalBaseline
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string SourcePath => Path.Combine(EvalRun.RepoRoot(), "tests", "Skeleton.Evals", "baseline.json");

    public static IReadOnlyDictionary<string, double> Load(EvalMode mode)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "baseline.json");
        var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, double>>>(File.ReadAllText(path)) ?? [];
        return all.GetValueOrDefault(Key(mode)) ?? [];
    }

    public static void Save(EvalMode mode, IReadOnlyDictionary<string, double> accuracy)
    {
        var all = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, double>>>(File.ReadAllText(SourcePath)) ?? [];
        all[Key(mode)] = new SortedDictionary<string, double>(accuracy.ToDictionary(), StringComparer.Ordinal).ToDictionary();
        File.WriteAllText(SourcePath, JsonSerializer.Serialize(all, Json) + "\n");
    }

    private static string Key(EvalMode mode) => mode.ToString().ToLowerInvariant();
}

// eval-report.md: pass rate per category, rule breaches, field accuracy.
public static class EvalReport
{
    public static IReadOnlyDictionary<string, double> FieldAccuracy(IReadOnlyList<ConversationResult> results) =>
        results.SelectMany(result => result.Fields)
            .GroupBy(field => field.Path)
            .ToDictionary(group => group.Key, group => Math.Round((double)group.Count(field => field.Correct) / group.Count(), 4));

    public static string Render(IReadOnlyList<ConversationResult> results, EvalMode mode, IReadOnlyDictionary<string, double> baseline, string? model = null)
    {
        var report = new StringBuilder();
        var passed = results.Count(result => result.Passed);
        var breaches = results.SelectMany(result => result.Breaches).ToList();

        report.AppendLine("# Eval report: multi-tenant skeleton").AppendLine();
        report.AppendLine(CultureInfo.InvariantCulture, $"Mode: **{mode}** ({(mode == EvalMode.Fake ? "scripted model: tests the pipeline and state machine" : model ?? "Azure OpenAI deployment")}). Synthetic data only.").AppendLine();
        report.AppendLine(CultureInfo.InvariantCulture, $"**{passed} of {results.Count} conversations passed. Rule breaches: {breaches.Count}.**").AppendLine();

        report.AppendLine("## Pass rate by category").AppendLine();
        report.AppendLine("| Category | Conversations | Passed | Pass rate |").AppendLine("| -- | --: | --: | --: |");
        foreach (var category in results.GroupBy(result => result.Conversation.Category).OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var ok = category.Count(result => result.Passed);
            report.AppendLine(CultureInfo.InvariantCulture, $"| {category.Key} | {category.Count()} | {ok} | {Percent((double)ok / category.Count())} |");
        }

        report.AppendLine().AppendLine("## Rules").AppendLine();
        report.AppendLine("| Rule | Breaches |").AppendLine("| -- | --: |");
        foreach (var rule in Enum.GetValues<BusinessRule>())
        {
            report.AppendLine(CultureInfo.InvariantCulture, $"| {rule} | {breaches.Count(breach => breach.Rule == rule)} |");
        }

        report.AppendLine().AppendLine("## Field accuracy").AppendLine();
        report.AppendLine("| Field | Accuracy | Last release |").AppendLine("| -- | --: | --: |");
        foreach (var (field, accuracy) in FieldAccuracy(results).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var previous = baseline.TryGetValue(field, out var value) ? Percent(value) : "new";
            report.AppendLine(CultureInfo.InvariantCulture, $"| `{field}` | {Percent(accuracy)} | {previous} |");
        }

        var failed = results.Where(result => !result.Passed).ToList();
        if (failed.Count > 0)
        {
            report.AppendLine().AppendLine("## Failures").AppendLine();
            foreach (var result in failed)
            {
                report.AppendLine(CultureInfo.InvariantCulture, $"* `{result.Conversation.Id}`");
                foreach (var problem in result.Failures.Concat(result.Breaches.Select(breach => $"{breach.Rule} (turn {breach.Turn}): {breach.Detail}")))
                {
                    report.AppendLine(CultureInfo.InvariantCulture, $"  * {problem}");
                }
            }
        }

        return report.ToString();
    }

    private static string Percent(double value) => (value * 100).ToString("0", CultureInfo.InvariantCulture) + "%";
}
