using Yanki.Core.Search;

namespace Yanki.Search.Tests;

/// <summary>The batch contract: index, edit, delete, commit with the feed position, restart (T9).</summary>
public sealed class IndexLifecycleTests
{
    private static readonly DateTime At = new(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task Edit_replaces_delete_removes_and_a_deletion_in_the_same_batch_wins()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument kept = TestIndex.Doc(conversation, 1, "zurafa ilk hali", At);
        SearchDocument deleted = TestIndex.Doc(conversation, 2, "zurafa silinecek", At.AddMinutes(1));
        await index.ApplyAsync([kept, deleted]);

        await index.ApplyAsync([kept with { Body = "kaplan ikinci hali" }]);
        await index.ApplyAsync([], deleted);

        Assert.Empty((await index.SearchAsync("zurafa", scopes)).Hits);
        SearchHitRecord edited = Assert.Single((await index.SearchAsync("kaplan", scopes)).Hits);
        Assert.Equal(kept.MessageId, edited.MessageId);
        Assert.Equal(kept.CreatedAt, edited.CreatedAt);
        Assert.Equal(2, index.Handle.DocumentCount); // the edited message and the deleted one's placeholder (P20 (dz))

        // A stale upsert and the deletion of the same message in one batch: the message stays deleted.
        await index.ApplyAsync([deleted with { Body = "zurafa geri geldi" }], deleted);
        Assert.Empty((await index.SearchAsync("zurafa", scopes)).Hits);
    }

    [Fact]
    public async Task Restart_continues_from_the_committed_position_and_drops_what_was_not_committed()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        Assert.Null(index.Handle.CommittedPosition);
        Guid conversation = Guid.NewGuid();
        SearchScope[] scopes = [TestIndex.Scope(conversation)];
        SearchDocument committed = TestIndex.Doc(conversation, 1, "commit edilen", At);
        await index.ApplyAsync([committed]);
        var position = new SearchFeedPosition(committed.MessageId, 41);
        await index.Handle.CommitAsync(position, CancellationToken.None);
        await index.ApplyAsync([TestIndex.Doc(conversation, 2, "commit edilmeyen", At.AddMinutes(1))]);
        Assert.Equal(2, (await index.SearchAsync("commit", scopes)).Hits.Count);

        await index.ReopenAsync();

        Assert.Equal(position, index.Handle.CommittedPosition);
        SearchHitRecord hit = Assert.Single((await index.SearchAsync("commit", scopes)).Hits);
        Assert.Equal(committed.MessageId, hit.MessageId);
    }

    [Fact]
    public async Task A_directory_has_one_open_handle_and_a_disposed_handle_refuses_work()
    {
        await using TestIndex index = await TestIndex.OpenAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await index.Engine.OpenAsync(index.Path, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await index.Engine.OpenAsync("relative\\path", CancellationToken.None));

        ISearchIndexHandle first = index.Handle;
        await index.ReopenAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await first.SearchAsync(new SearchIndexQuery("x", [TestIndex.Scope(Guid.NewGuid())], [], null, null, 10, default), CancellationToken.None));
    }
}
