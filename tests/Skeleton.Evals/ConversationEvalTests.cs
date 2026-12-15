using Skeleton.Evals.Harness;

namespace Skeleton.Evals;

// One test per conversation, so a failure names the conversation and says what went wrong.
public sealed class ConversationEvalTests(EvalRun run)
{
    public static TheoryData<string> Conversations() => new(ConversationLoader.Conversations.Select(conversation => conversation.Id));

    [Theory]
    [MemberData(nameof(Conversations))]
    public async Task Conversation_passes(string id)
    {
        var result = (await run.ResultsAsync()).Single(result => result.Conversation.Id == id);

        var problems = result.Failures
            .Concat(result.Breaches.Select(breach => $"RULE BREACH {breach.Rule} (turn {breach.Turn}): {breach.Detail}"))
            .ToList();
        problems.ShouldBeEmpty($"{result.Conversation.File}:\n  {string.Join("\n  ", problems)}");
    }
}
