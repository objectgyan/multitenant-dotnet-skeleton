using Skeleton.Core.Conversation;
using Skeleton.Core.Tenancy;
using Skeleton.Infrastructure.Data;

namespace Skeleton.Integration.Tests.Data;

[Collection(TenantDatabaseCollection.Name)]
public sealed class ConversationStoreTests(TenantDatabaseFixture db)
{
    private static readonly TenantContext Northside = TenantDatabaseFixture.Northside;
    private static readonly TenantContext Harbour = TenantDatabaseFixture.Harbour;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_state_and_transcript_round_trip()
    {
        var session = await db.Sessions.CreateAsync(Northside, Ct);
        var state = BookingState.Start() with { Pending = BookingForm.BikeType };

        (await db.Conversations.AppendAsync(Northside, session.Id, 0, state, [new(Speaker.Assistant, "Hi"), new(Speaker.Customer, "book a repair")], Ct)).ShouldBeTrue();

        var snapshot = (await db.Conversations.LoadAsync(Northside, session.Id, Ct))!;
        snapshot.State.Pending.ShouldBe(BookingForm.BikeType);
        snapshot.Turns.ShouldBe([new TranscriptEntry(Speaker.Assistant, "Hi"), new TranscriptEntry(Speaker.Customer, "book a repair")]);
    }

    [Fact]
    public async Task A_turn_computed_from_a_stale_transcript_isnt_saved()
    {
        var session = await db.Sessions.CreateAsync(Northside, Ct);
        await db.Conversations.AppendAsync(Northside, session.Id, 0, BookingState.Start(), [new(Speaker.Assistant, "Hi")], Ct);

        var first = db.Conversations.AppendAsync(Northside, session.Id, 1, BookingState.Start(), [new(Speaker.Customer, "one")], Ct);
        var second = db.Conversations.AppendAsync(Northside, session.Id, 1, BookingState.Start(), [new(Speaker.Customer, "two")], Ct);
        var results = await Task.WhenAll(first, second);

        results.Count(saved => saved).ShouldBe(1);
        (await db.Conversations.LoadAsync(Northside, session.Id, Ct))!.Turns.Count.ShouldBe(2);
    }

    [Fact]
    public async Task Another_tenant_can_neither_read_nor_append_to_a_transcript()
    {
        var session = await db.Sessions.CreateAsync(Northside, Ct);
        await db.Conversations.AppendAsync(Northside, session.Id, 0, BookingState.Start(), [new(Speaker.Assistant, "Hi")], Ct);

        (await db.Conversations.LoadAsync(Harbour, session.Id, Ct)).ShouldBeNull();
        (await db.Conversations.AppendAsync(Harbour, session.Id, 1, BookingState.Start(), [new(Speaker.Customer, "sneaky")], Ct)).ShouldBeFalse();
        (await db.CountAsOwnerAsync("SELECT count(*) FROM chat_turns WHERE session_id = @id", ("id", session.Id))).ShouldBe(1);
    }

    [Fact]
    public async Task Migrating_again_changes_nothing()
    {
        await DatabaseMigrator.MigrateAsync(new PostgresSettings(db.OwnerConnection, entra: null), [TenantDatabaseFixture.AppRole], Ct);

        await db.Factory.EnsureRowLevelSecurityAppliesAsync(Ct);
        (await db.Directory.FindAsync(Northside.TenantId, Ct)).ShouldNotBeNull();
    }

    [Fact]
    public void App_roles_are_read_as_names_with_optional_object_ids()
    {
        var id = Guid.NewGuid();

        DatabaseMigrator.ParseAppRoles($"skeleton_api={id}, skeleton_app").ShouldBe([new AppRole("skeleton_api", id), new AppRole("skeleton_app")]);
        Should.Throw<FormatException>(() => DatabaseMigrator.ParseAppRoles("skeleton_api=not-a-guid"));
    }
}
