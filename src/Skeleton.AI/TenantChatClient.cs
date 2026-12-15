using System.Diagnostics;
using System.Runtime.CompilerServices;
using Skeleton.Core.Tenancy;
using Microsoft.Extensions.AI;

namespace Skeleton.AI;

// The outermost layer of the model pipeline, one per tenant. It closes over the TenantContext,
// so the tenant is never a parameter. Every call gets a span tagged with the tenant (the gen_ai
// span from the OpenTelemetry layer is its child), and its token usage is counted for that
// tenant. Nothing here reads or records message content.
public sealed class TenantChatClient(IChatClient inner, TenantContext tenant) : DelegatingChatClient(inner)
{
    public const string ActivityName = "skeleton.model.call";

    public TenantContext Tenant { get; } = tenant ?? throw new ArgumentNullException(nameof(tenant));

    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        using var call = new Call(Tenant.TenantId.Value);
        try
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            call.Succeeded(response.Usage, response.ModelId);
            return response;
        }
        catch (Exception exception)
        {
            call.Failed(exception);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var call = new Call(Tenant.TenantId.Value);
        UsageDetails? usage = null;
        string? model = null;

        await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await updates.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (Exception exception)
            {
                call.Failed(exception);
                throw;
            }

            var update = updates.Current;
            model ??= update.ModelId;
            foreach (var content in update.Contents.OfType<UsageContent>())
            {
                usage ??= new UsageDetails();
                usage.Add(content.Details);
            }

            yield return update;
        }

        call.Succeeded(usage, model);
    }

    // One call's span and metrics. Disposing records the outcome; until Succeeded runs, a call
    // that ends (an exception, or a stream abandoned part way) counts as failed.
    private sealed class Call : IDisposable
    {
        private readonly string _tenant;
        private readonly Activity? _activity;
        private readonly long _started = Stopwatch.GetTimestamp();
        private string _outcome = "failed";

        public Call(string tenant)
        {
            _tenant = tenant;
            _activity = ModelTelemetry.Source.StartActivity(ActivityName, ActivityKind.Internal);
            _activity?.SetTag(ModelTelemetry.TenantTag, tenant);
        }

        public void Succeeded(UsageDetails? usage, string? model)
        {
            _outcome = "ok";
            _activity?.SetTag(ModelTelemetry.ModelTag, model);
            Count(usage?.InputTokenCount, "input", model);
            Count(usage?.OutputTokenCount, "output", model);
        }

        // The exception's type only: messages from the client can quote the request. A call the
        // tenant's budget refused never reached the model, so it isn't counted as a failure.
        public void Failed(Exception exception)
        {
            _outcome = exception switch
            {
                OperationCanceledException => "cancelled",
                TenantCapacityException => "rejected",
                _ => "failed",
            };
            var type = ModelCallException.TypeOf(exception);
            _activity?.SetTag(ModelTelemetry.ErrorTypeTag, type);
            _activity?.SetStatus(ActivityStatusCode.Error, type);
        }

        public void Dispose()
        {
            ModelTelemetry.Calls.Add(1, Tenant(), new(ModelTelemetry.OutcomeTag, _outcome));
            ModelTelemetry.Duration.Record(Stopwatch.GetElapsedTime(_started).TotalSeconds, Tenant());
            _activity?.SetTag(ModelTelemetry.OutcomeTag, _outcome);
            _activity?.Dispose();
        }

        private void Count(long? tokens, string type, string? model)
        {
            if (tokens is not { } count)
            {
                return;
            }

            ModelTelemetry.Tokens.Add(count, Tenant(), new(ModelTelemetry.TokenTypeTag, type), new(ModelTelemetry.ModelTag, model));
            _activity?.SetTag($"gen_ai.usage.{type}_tokens", count);
        }

        private KeyValuePair<string, object?> Tenant() => new(ModelTelemetry.TenantTag, _tenant);
    }
}
