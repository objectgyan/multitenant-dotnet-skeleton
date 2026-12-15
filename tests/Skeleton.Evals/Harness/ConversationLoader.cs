using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Skeleton.Evals.Harness;

public static class ConversationLoader
{
    public static string Directory => Path.Combine(AppContext.BaseDirectory, "conversations");

    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .Build();

    private static readonly Lazy<IReadOnlyList<EvalConversation>> All = new(Load);

    public static IReadOnlyList<EvalConversation> Conversations => All.Value;

    public static EvalConversation Get(string id) => Conversations.Single(conversation => conversation.Id == id);

    public static EvalConversation Parse(string yaml, string category, string file)
    {
        EvalConversation? parsed;
        try
        {
            parsed = Yaml.Deserialize<EvalConversation>(yaml);
        }
        catch (YamlDotNet.Core.YamlException exception)
        {
            throw new InvalidDataException($"{file} line {exception.Start.Line}: {exception.Message}", exception);
        }

        var conversation = parsed ?? throw new InvalidDataException($"{file} is empty.");
        conversation.Category = category;
        conversation.File = file;

        if (string.IsNullOrWhiteSpace(conversation.Id) || conversation.Turns.Count == 0 || string.IsNullOrWhiteSpace(conversation.Tenant))
        {
            throw new InvalidDataException($"{file} needs an id, a tenant and at least one turn.");
        }

        return conversation;
    }

    private static IReadOnlyList<EvalConversation> Load()
    {
        var conversations = System.IO.Directory
            .EnumerateFiles(Directory, "*.yaml", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal)
            .Select(file => Parse(File.ReadAllText(file), Path.GetFileName(Path.GetDirectoryName(file))!, Path.GetRelativePath(Directory, file)))
            .ToList();

        var duplicate = conversations.GroupBy(conversation => conversation.Id).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidDataException($"Conversation id '{duplicate.Key}' is used twice.");
        }

        return conversations;
    }
}
