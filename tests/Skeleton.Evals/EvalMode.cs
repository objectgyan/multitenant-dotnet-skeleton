namespace Skeleton.Evals;

// Evals use the scripted fake model unless SKELETON_EVALS_LIVE=1, which calls the Azure OpenAI
// deployment. CI runs the fake mode on every push and pull request.
public enum EvalMode
{
    Fake,
    Live,
}

public static class EvalModes
{
    public const string LiveVariable = "SKELETON_EVALS_LIVE";

    public static EvalMode FromEnvironment() => From(Environment.GetEnvironmentVariable(LiveVariable));

    public static EvalMode From(string? liveVariable) => liveVariable == "1" ? EvalMode.Live : EvalMode.Fake;
}
