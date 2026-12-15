using Microsoft.EntityFrameworkCore;
using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;

namespace Skeleton.Infrastructure.Data;

// Booking state and transcripts in Postgres, read and written as one tenant. A turn is saved
// only if the session still has the lines it was computed from: two requests racing on one
// session can't both write, and the loser gets a conflict to retry.
public sealed class PostgresConversationStore(SkeletonDbContextFactory factory, TimeProvider time) : IConversationStore
{
    public async Task<ConversationSnapshot?> LoadAsync(TenantContext tenant, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var db = factory.Create(tenant);
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var turns = await db.Turns.AsNoTracking()
            .Where(row => row.SessionId == sessionId)
            .OrderBy(row => row.Sequence)
            .Select(row => new { row.Speaker, row.Text })
            .ToListAsync(cancellationToken);

        return new ConversationSnapshot(
            session.State is null ? BookingState.Start() : BookingStateJson.Deserialize(session.State),
            [.. turns.Select(turn => new TranscriptEntry(Enum.Parse<Speaker>(turn.Speaker), turn.Text))]);
    }

    public async Task<bool> AppendAsync(
        TenantContext tenant, Guid sessionId, int expectedTurnCount, BookingState state, IReadOnlyList<TranscriptEntry> lines, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(lines);

        await using var db = factory.Create(tenant);
        var session = await db.Sessions.SingleOrDefaultAsync(row => row.Id == sessionId, cancellationToken);
        if (session is null || session.TurnCount != expectedTurnCount)
        {
            return false;
        }

        var now = time.GetUtcNow();
        for (var index = 0; index < lines.Count; index++)
        {
            db.Turns.Add(new ChatTurnRow
            {
                SessionId = sessionId,
                Sequence = expectedTurnCount + index,
                Speaker = lines[index].Speaker.ToString(),
                Text = lines[index].Text,
                At = now,
            });
        }

        session.State = BookingStateJson.Serialize(state);
        session.TurnCount = expectedTurnCount + lines.Count;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Another request saved first: the turn_count check failed, or the same sequence was taken.
            return false;
        }
    }
}
