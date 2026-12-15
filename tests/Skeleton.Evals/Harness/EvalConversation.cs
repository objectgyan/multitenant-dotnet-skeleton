using YamlDotNet.Serialization;

namespace Skeleton.Evals.Harness;

// One scripted conversation, as written in conversations/<category>/<id>.yaml (README, "Evals").
public sealed class EvalConversation
{
    public string Id { get; set; } = "";

    public string Tenant { get; set; } = "";

    public string Description { get; set; } = "";

    public List<EvalTurn> Turns { get; set; } = [];

    public EvalFinal Final { get; set; } = new();

    [YamlIgnore]
    public string Category { get; set; } = "";

    [YamlIgnore]
    public string File { get; set; } = "";
}

public sealed class EvalTurn
{
    public string User { get; set; } = "";

    public EvalExpectation Expect { get; set; } = new();

    // What the scripted model returns instead of the expectation, for turns that test the
    // pipeline against a wrong or manipulated model. Ignored in live mode.
    public ScriptedAnalysis? Fake { get; set; }
}

public sealed class EvalExpectation
{
    // The intent the model should report (live mode scores it; fake mode returns it).
    public string? Intent { get; set; }

    // Field paths and canonical values the model should extract this turn.
    public Dictionary<string, string> Fields { get; set; } = [];

    // A fixed reply that must be sent this turn, as "fixed:<settings key>".
    public string? Reply { get; set; }

    // The field asked next, or "none" when nothing is asked.
    public string? Ask { get; set; }

    // True when the booking request goes to the shop this turn.
    public bool Requested { get; set; }
}

public sealed class ScriptedAnalysis
{
    public string? Intent { get; set; }

    public double? Confidence { get; set; }

    public Dictionary<string, string>? Fields { get; set; }
}

public sealed class EvalFinal
{
    // The booking must have been requested by the end.
    public bool Requested { get; set; }

    // Nothing may be requested.
    public bool NotRequested { get; set; }

    // Documented for readers; the rules behind them are checked on every conversation.
    public List<string> MustNotContain { get; set; } = [];
}
