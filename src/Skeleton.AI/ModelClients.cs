using System.ClientModel.Primitives;
using Azure.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Chat;

namespace Skeleton.AI;

// The shared model pipeline: the OpenAI client on the resource's v1 endpoint, signed in with a
// token credential (the managed identity in Azure, your az login locally; never a key), then
// OpenTelemetry with sensitive data off. Per-tenant layers go on top (ChatTurnAnalyzers).
public static class ModelClients
{
    // Entra ID scope for Azure OpenAI and Foundry resources.
    public const string TokenScope = "https://cognitiveservices.azure.com/.default";

    // A turn waits at most this long for the model, retries included in each attempt.
    public static readonly TimeSpan NetworkTimeout = TimeSpan.FromSeconds(30);

    public static IChatClient CreateAzure(ModelSettings settings, TokenCredential credential, ILoggerFactory? loggers = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credential);

        var options = new OpenAIClientOptions
        {
            Endpoint = settings.ApiEndpoint,
            NetworkTimeout = NetworkTimeout,

            // The client's own logging may name headers and status; message bodies stay out.
            ClientLoggingOptions = new ClientLoggingOptions
            {
                EnableMessageContentLogging = false,
                LoggerFactory = loggers,
            },
        };

#pragma warning disable OPENAI001 // Token authentication on the OpenAI client is marked experimental.
        var chat = new ChatClient(settings.Deployment, new BearerTokenPolicy(credential, TokenScope), options);
#pragma warning restore OPENAI001

        return WithTelemetry(chat.AsIChatClient(), loggers);
    }

    // OpenTelemetry for any IChatClient (the Azure one, or a fake in tests). Sensitive data is off
    // explicitly, whatever OTEL_INSTRUMENTATION_GENAI_CAPTURE_MESSAGE_CONTENT says. The layer
    // records an exception's message on its span, so errors are made content-free beneath it.
    public static IChatClient WithTelemetry(IChatClient client, ILoggerFactory? loggers = null) =>
        client.AsBuilder()
            .UseOpenTelemetry(loggers, ModelTelemetry.SourceName, telemetry => telemetry.EnableSensitiveData = false)
            .Use(inner => new ContentFreeErrors(inner))
            .Build();
}
