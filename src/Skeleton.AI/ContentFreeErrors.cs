using System.ClientModel;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Skeleton.AI;

// A model call that failed, without the original message: a service error can quote the
// request, and the OpenTelemetry layer records an exception's message on its span. Only the
// original type and HTTP status are kept, and the original isn't attached.
public sealed class ModelCallException(string errorType, int? status)
    : Exception($"The model call failed: {errorType}{(status is { } code ? $", status {code}" : "")}.")
{
    public string ErrorType { get; } = errorType;

    public int? Status { get; } = status;

    // The original type and status of any failure, for logs and tags.
    public static string TypeOf(Exception exception) =>
        exception is ModelCallException model ? model.ErrorType : exception.GetType().Name;

    public static int? StatusOf(Exception exception) => exception switch
    {
        ModelCallException model => model.Status,
        ClientResultException client => client.Status,
        _ => null,
    };
}

// Sits between the OpenTelemetry layer and the Azure client, so nothing outside the client
// sees an exception message from the service. Cancellation passes through unchanged.
public sealed class ContentFreeErrors(IChatClient inner) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not ModelCallException)
        {
            throw Replace(exception);
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    yield break;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not ModelCallException)
            {
                throw Replace(exception);
            }

            yield return updates.Current;
        }
    }

    private static ModelCallException Replace(Exception exception) =>
        new(ModelCallException.TypeOf(exception), ModelCallException.StatusOf(exception));
}
