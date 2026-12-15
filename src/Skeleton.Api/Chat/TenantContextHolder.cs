using Skeleton.Core.Tenancy;

namespace Skeleton.Api.Chat;

// Holds the request's TenantContext (scoped). Only the entry and session checks set it, and
// only once: nothing later in the request, including endpoints, tools or model output, can
// replace it. Inject TenantContext itself to read it; that fails if no tenant was resolved.
public sealed class TenantContextHolder
{
    private TenantContext? _current;

    public bool IsSet => _current is not null;

    public TenantContext Current => _current ?? throw new InvalidOperationException("No tenant has been resolved for this request.");

    public void Set(TenantContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (_current is not null)
        {
            throw new InvalidOperationException("The tenant for this request is already set and can't change.");
        }

        _current = context;
    }
}
