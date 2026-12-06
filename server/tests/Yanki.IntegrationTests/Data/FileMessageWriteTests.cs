using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Yanki.Core.Conversations;
using Yanki.Core.Data;
using Yanki.Core.Domain;
using Yanki.Core.Files;
using Yanki.Core.Identity;
using Yanki.Data;
using Yanki.Data.Chat;
using Yanki.Data.Modeling;
using Yanki.Files;
using Yanki.Server.FileMessages;

namespace Yanki.IntegrationTests.Data;

/// <summary>
/// M4 (m4-files-message; docs/protocol.md "Dosya mesajı (T10)", "Gönderim (M4)", "Tarama sonucunun yazımı"): the file
/// message's write batches and reads against a real SQL Server, and the race of a verdict with the send of the same file
/// (the lock order). Completed uploads are seeded as the upload's complete leaves them (<see cref="FileMessageSeed"/>).
/// </summary>
public sealed class FileMessageWriteTests(YankiDatabaseFixture fixture) : IClassFixture<YankiDatabaseFixture>
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private IChatMessageWriter Writer => fixture.Resolve<IChatMessageWriter>();

    private SqlAttachmentVerdictWriter Verdicts => new(fixture.Resolve<SqlConnectionSource>(), fixture.Clock);

    private DateTime Now => fixture.Clock.GetUtcNow().UtcDateTime;

    /// <summary>A send binds its files in request order and every read path carries them with their state.</summary>
    [RequiresSqlServerFact]
    public async Task A_file_message_binds_its_attachments_in_order_and_every_read_carries_them()
    {
        (Guid conversation, Guid sender, Guid reader) = await GroupAsync("bind-");
        Guid[] ids = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Name = "foto.png", MediaType = "image/png", Width = 640, Height = 480, Placeholder = "LEHV6nWB2yk8", State = ScanStatus.Clean, HasPreview = true },
            new FileMessageSeed.Row(conversation, sender));

        AppendResult appended = await Writer.AppendAsync(FileSend(conversation, sender, string.Empty, ids[1], ids[0]), Ct);

        Assert.Equal(AppendStatus.Appended, appended.Status);
        ChatMessageRecord message = appended.Message!;
        Assert.Equal(MessageKind.File, message.Kind);
        Assert.Equal(string.Empty, message.Body);
        Assert.Equal(new[] { ids[1], ids[0] }, message.Attachments!.Select(static a => a.Id));
        Assert.Equal(ScanStatus.Pending, message.Attachments![0].State);
        Assert.Equal(
            new AttachmentRecord(ids[0], "foto.png", "image/png", 1234, 640, 480, "LEHV6nWB2yk8", ScanStatus.Clean, HasPreview: true),
            message.Attachments![1]);

        // The history page, the delivery reads (gap fill, catch-up, replay) and the duplicate read the same list.
        HistoryPage history = (await fixture.Resolve<IConversationReader>().ReadHistoryAsync(conversation, reader, new HistoryQuery(HistoryDirection.Latest, 0, 10), Ct))!;
        IDeliveryReader delivery = fixture.Resolve<IDeliveryReader>();
        ForwardPage forward = (await delivery.ReadForwardAsync(conversation, 0, null, 10, Ct))!;
        RecentPage recent = await delivery.ReadRecentAsync(message.CreatedAt.AddSeconds(-1), null, 1000, Ct);
        IReadOnlyList<ReplayReadResult> replay = await delivery.ReadReplayAsync(reader, [new ReplayRead(conversation, 0, null, null, null, 10)], Ct);
        foreach (ChatMessageRecord read in new[]
        {
            history.Messages.Single(),
            forward.Messages.Single(),
            recent.Messages.Single(m => m.Message.Id == message.Id).Message,
            replay.Single().Appended.Single(),
        })
        {
            Assert.Equal(message.Attachments, read.Attachments);
            Assert.Equal(MessageKind.File, read.Kind);
        }

        Assert.Equal(2, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE message_id = @m AND position = CASE WHEN id = @a THEN 1 ELSE 0 END;",
            Ct,
            new SqlParameter("@m", MessageIdStorage.ToBytes(message.Id)),
            new SqlParameter("@a", MessageIdStorage.ToBytes(ids[0]))));

        // Every other shape of the batch with attachments (reply, mentioned users, everyone) binds the same way.
        var rule = new EveryoneMentionRule(100, ConversationRoleRequirement.Nobody);
        for (int shape = 1; shape < 8; shape++)
        {
            Guid[] one = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
            ChatAppendRequest request = FileSend(conversation, sender, "shape", one[0]) with
            {
                ParentId = (shape & 4) != 0 ? message.Id : null,
                Mentions = (shape & 3) == 0 ? null : new MessageMentions((shape & 2) != 0 ? [reader] : [], Everyone: (shape & 1) != 0),
                Everyone = (shape & 1) != 0 ? rule : null,
            };
            AppendResult shaped = await Writer.AppendAsync(request, Ct);
            Assert.Equal(AppendStatus.Appended, shaped.Status);
            Assert.Equal(one[0], shaped.Message!.Attachments!.Single().Id);
        }
    }

    /// <summary>
    /// Step 8: every reason gives the one status, spends no seq and binds nothing (the good file of the same send stays
    /// free); membership comes before it and the archive after it.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task Every_refusal_reason_gives_the_one_status_and_spends_nothing()
    {
        (Guid conversation, Guid sender, Guid other) = await GroupAsync("refuse-");
        (Guid elsewhere, _, _) = await GroupAsync("refuse-elsewhere-", sender);
        Guid[] seeded = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender),
            new FileMessageSeed.Row(conversation, other),
            new FileMessageSeed.Row(elsewhere, sender),
            new FileMessageSeed.Row(conversation, sender) { Stored = false },
            new FileMessageSeed.Row(conversation, sender) { State = ScanStatus.Infected },
            new FileMessageSeed.Row(conversation, sender) { CreatedAt = Now - FileContract.UnboundUploadLifetime - TimeSpan.FromMinutes(1) },
            new FileMessageSeed.Row(conversation, sender));
        Guid good = seeded[0];
        Guid alreadyBound = seeded[6];
        Guid[] thumbnail = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = good, MediaType = "image/jpeg" });
        Assert.Equal(AppendStatus.Appended, (await Writer.AppendAsync(FileSend(conversation, sender, "first", alreadyBound), Ct)).Status);

        Guid[] reasons = [Guid.CreateVersion7(), seeded[1], seeded[2], seeded[3], seeded[4], seeded[5], alreadyBound, thumbnail[0]];
        foreach (Guid bad in reasons)
        {
            AppendResult refused = await Writer.AppendAsync(FileSend(conversation, sender, "x", good, bad), Ct);
            Assert.Equal(AppendStatus.AttachmentRejected, refused.Status);
        }

        Assert.Equal(1, await LastSeqAsync(conversation));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @a AND message_id IS NOT NULL;", Ct, new SqlParameter("@a", MessageIdStorage.ToBytes(good))));

        // Order: membership before step 8, step 8 before the archive (the lock-free path of an archived conversation).
        Guid[] outsiders = await fixture.CreateUsersAsync(1, "refuse-outsider-", Ct);
        Assert.Equal(AppendStatus.NotMember, (await Writer.AppendAsync(FileSend(conversation, outsiders[0], "x", seeded[3]), Ct)).Status);
        await ExecuteAsync("UPDATE conversations SET archived = 1 WHERE id = @c;", new SqlParameter("@c", conversation));
        Assert.Equal(AppendStatus.AttachmentRejected, (await Writer.AppendAsync(FileSend(conversation, sender, "x", good, seeded[4]), Ct)).Status);
        Assert.Equal(AppendStatus.Archived, (await Writer.AppendAsync(FileSend(conversation, sender, "x", good), Ct)).Status);
        Assert.Equal(1, await LastSeqAsync(conversation));
    }

    /// <summary>Step 4: a retry acks the original; its attachment ids are ignored, so it never meets "already bound".</summary>
    [RequiresSqlServerFact]
    public async Task A_retry_of_a_send_with_attachments_answers_the_original()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("retry-");
        Guid[] ids = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
        ChatAppendRequest send = FileSend(conversation, sender, "caption", ids[0]);
        AppendResult first = await Writer.AppendAsync(send, Ct);
        Assert.Equal(AppendStatus.Appended, first.Status);

        AppendResult same = await Writer.AppendAsync(send, Ct);
        AppendResult changed = await Writer.AppendAsync(send with { AttachmentIds = [Guid.CreateVersion7()], Body = "other" }, Ct);
        foreach (AppendResult retry in new[] { same, changed })
        {
            Assert.Equal(AppendStatus.Duplicate, retry.Status);
            Assert.Equal(first.Message!.Id, retry.Message!.Id);
            Assert.Equal(first.Message.Attachments, retry.Message.Attachments);
        }

        Assert.Equal(1, await LastSeqAsync(conversation));
    }

    /// <summary>
    /// The race of risk 7: a verdict and a send of the same file. Both take the conversation row first, so either the
    /// verdict sees the file unbound (no rev; the send's event carries the new state) or bound (a rev; the publication
    /// carries it). Never "scanning" without a later rev. Both orders by hand, then many pairs at once.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_verdict_racing_a_send_of_the_same_file_ends_in_one_of_two_consistent_outcomes()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("race-");

        // The verdict first: no rev; the send reads the new state under the row lock.
        Guid[] before = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
        Assert.Null(await Verdicts.WriteAsync(Verdict(before[0], ScanStatus.Clean), Ct));
        AppendResult sentAfter = await Writer.AppendAsync(FileSend(conversation, sender, string.Empty, before[0]), Ct);
        Assert.Equal(ScanStatus.Clean, sentAfter.Message!.Attachments!.Single().State);
        Assert.Equal(0, await LastRevAsync(conversation));

        // The send first: the event says scanning, the verdict takes a rev and the message read back carries the state.
        Guid[] after = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
        AppendResult sentBefore = await Writer.AppendAsync(FileSend(conversation, sender, string.Empty, after[0]), Ct);
        Assert.Equal(ScanStatus.Pending, sentBefore.Message!.Attachments!.Single().State);
        VerdictPublication publication = (await Verdicts.WriteAsync(Verdict(after[0], ScanStatus.Clean), Ct))!;
        Assert.Equal(new VerdictPublication(conversation, sentBefore.Message.Id, 1), publication);
        Assert.Equal(FileJobs.VerdictPublishPayload(publication), await fixture.ScalarAsync<string>(
            "SELECT payload FROM jobs WHERE type = @t AND dedupe_key = @k AND state = 0;",
            Ct,
            new SqlParameter("@t", FileJobs.VerdictPublishJobType),
            new SqlParameter("@k", FileJobs.VerdictPublishDedupeKey(publication))));
        (ChatMessageRecord published, _) = (await Verdicts.ReadPublishedAsync(publication, Ct))!.Value;
        Assert.Equal(1, published.Rev);
        Assert.Equal(ScanStatus.Clean, published.Attachments!.Single().State);

        // Many pairs at once, each on its own file of the same conversation (one row lock orders them all).
        const int pairs = 40;
        Guid[] files = await SeedAsync([.. Enumerable.Range(0, pairs).Select(_ => new FileMessageSeed.Row(conversation, sender))]);
        var results = await Task.WhenAll(files.Select(file => Task.Run(async () =>
        {
            Task<AppendResult> send = Task.Run(() => Writer.AppendAsync(FileSend(conversation, sender, string.Empty, file), Ct));
            Task<VerdictPublication?> verdict = Task.Run(() => Verdicts.WriteAsync(Verdict(file, ScanStatus.Infected), Ct));
            return (Sent: await send, Publication: await verdict);
        })));

        int published2 = 0;
        foreach ((AppendResult sent, VerdictPublication? pub) in results)
        {
            if (sent.Status == AppendStatus.AttachmentRejected)
            {
                // The verdict came first and found the file harmful: refused at step 8, nothing to publish.
                Assert.Null(pub);
                continue;
            }

            Assert.Equal(AppendStatus.Appended, sent.Status);
            AttachmentRecord carried = sent.Message!.Attachments!.Single();
            Assert.Equal(ScanStatus.Pending, carried.State);
            Assert.NotNull(pub);
            Assert.Equal(sent.Message.Id, pub!.MessageId);
            (ChatMessageRecord read, _) = (await Verdicts.ReadPublishedAsync(pub, Ct))!.Value;
            Assert.Equal(ScanStatus.Infected, read.Attachments!.Single().State);
            published2++;
        }

        // Every rev of the conversation belongs to a publication: none was spent for nothing, none is missing, and each
        // was committed with its publication's job.
        Assert.Equal(1 + published2, await LastRevAsync(conversation));
        Assert.Equal(1 + published2, await PublishJobsAsync(conversation));
    }

    /// <summary>The sweeper condemns an unbound file (<c>deleted_at</c>) before removing its content: a send refuses it.</summary>
    [RequiresSqlServerFact]
    public async Task A_file_condemned_between_upload_and_send_is_refused()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("condemned-");
        Guid[] ids = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
        await ExecuteAsync(
            "UPDATE attachments SET deleted_at = @now WHERE id = @a;",
            new SqlParameter("@now", Now),
            new SqlParameter("@a", MessageIdStorage.ToBytes(ids[0])));

        Assert.Equal(AppendStatus.AttachmentRejected, (await Writer.AppendAsync(FileSend(conversation, sender, "x", ids[0]), Ct)).Status);
        Assert.Equal(0, await LastSeqAsync(conversation));
    }

    /// <summary>A deleted message and an unbound file spend no rev; a thumbnail found clean gives its file a preview.</summary>
    [RequiresSqlServerFact]
    public async Task A_verdict_spends_a_rev_only_on_a_visible_change_of_a_live_message()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("verdict-");
        Guid[] ids = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender),
            new FileMessageSeed.Row(conversation, sender),
            new FileMessageSeed.Row(conversation, sender) { MediaType = "image/png", Width = 10, Height = 10 });
        Guid unbound = ids[0];
        Guid deletedFile = ids[1];
        Guid image = ids[2];
        Guid[] thumb = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = image, MediaType = "image/webp" });

        // Unbound: the row only.
        Assert.Null(await Verdicts.WriteAsync(Verdict(unbound, ScanStatus.Skipped, ScanDetail.NoProof), Ct));
        Assert.Equal((byte)ScanStatus.Skipped, await StateAsync(unbound));

        // Deleted message: the row only; the delete condemned the file and the message carries none.
        AppendResult sent = await Writer.AppendAsync(FileSend(conversation, sender, "gone", deletedFile), Ct);
        DeleteResult deleted = await Writer.DeleteAsync(conversation, sent.Message!.Id, sender, Ct);
        Assert.Equal(DeleteStatus.Deleted, deleted.Status);
        Assert.Null(deleted.Message!.Attachments);
        Assert.Equal(1, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @a AND deleted_at IS NOT NULL AND message_id IS NOT NULL;",
            Ct,
            new SqlParameter("@a", MessageIdStorage.ToBytes(deletedFile))));
        long revAfterDelete = await LastRevAsync(conversation);
        Assert.Null(await Verdicts.WriteAsync(Verdict(deletedFile, ScanStatus.Clean), Ct));
        Assert.Equal((byte)ScanStatus.Clean, await StateAsync(deletedFile));
        Assert.Equal(revAfterDelete, await LastRevAsync(conversation));

        // A deleted message's file cannot be bound again.
        Assert.Equal(AppendStatus.AttachmentRejected, (await Writer.AppendAsync(FileSend(conversation, sender, "again", deletedFile), Ct)).Status);

        // The thumbnail of a bound image: clean gives the file its preview, a new rev; the same verdict again changes nothing.
        AppendResult imageSent = await Writer.AppendAsync(FileSend(conversation, sender, string.Empty, image), Ct);
        VerdictPublication preview = (await Verdicts.WriteAsync(Verdict(thumb[0], ScanStatus.Clean), Ct))!;
        Assert.Equal(imageSent.Message!.Id, preview.MessageId);
        Assert.True((await Verdicts.ReadPublishedAsync(preview, Ct))!.Value.Message.Attachments!.Single().HasPreview);
        Assert.Null(await Verdicts.WriteAsync(Verdict(thumb[0], ScanStatus.Clean), Ct));

        // The file found harmful: state and preview change in one rev, the thumbnail is harmful too, and nothing moves a
        // harmful file back.
        VerdictPublication harmful = (await Verdicts.WriteAsync(Verdict(image, ScanStatus.Infected), Ct))!;
        Assert.Equal(preview.Rev + 1, harmful.Rev);
        AttachmentRecord shown = (await Verdicts.ReadPublishedAsync(harmful, Ct))!.Value.Message.Attachments!.Single();
        Assert.Equal((ScanStatus.Infected, false), (shown.State, shown.HasPreview));
        Assert.Equal((byte)ScanStatus.Infected, await StateAsync(thumb[0]));
        Assert.Null(await Verdicts.WriteAsync(Verdict(image, ScanStatus.Clean), Ct));
        Assert.Equal((byte)ScanStatus.Infected, await StateAsync(image));

        // A job for each of the two revs, none for the verdicts that spent none.
        Assert.Equal(2, await PublishJobsAsync(conversation));
    }

    /// <summary>
    /// A thumbnail may be completed and scanned before its file is completed, and after its file was found harmful: the
    /// preview still reaches the file through the file's own verdict, and the late thumbnail of a harmful file is harmful.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_thumbnail_scanned_out_of_order_with_its_file_ends_in_the_same_state()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("thumb-order-");

        // Clean thumbnail first, its file completed only afterwards: the file's verdict gives the preview, in its own rev.
        Guid image = Guid.CreateVersion7();
        Guid[] early = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = image, MediaType = "image/webp" });
        Assert.Null(await Verdicts.WriteAsync(Verdict(early[0], ScanStatus.Clean), Ct));
        await SeedAsync(new FileMessageSeed.Row(conversation, sender) { Id = image, MediaType = "image/png", Width = 10, Height = 10 });
        AppendResult sent = await Writer.AppendAsync(FileSend(conversation, sender, string.Empty, image), Ct);
        Assert.False(sent.Message!.Attachments!.Single().HasPreview);
        VerdictPublication clean = (await Verdicts.WriteAsync(Verdict(image, ScanStatus.Clean), Ct))!;
        AttachmentRecord shown = (await Verdicts.ReadPublishedAsync(clean, Ct))!.Value.Message.Attachments!.Single();
        Assert.Equal((ScanStatus.Clean, true), (shown.State, shown.HasPreview));

        // A harmful file whose thumbnail is completed after the verdict: the thumbnail is stored harmful, no rev, no preview.
        Guid[] harmful = await SeedAsync(new FileMessageSeed.Row(conversation, sender) { MediaType = "image/png", Width = 10, Height = 10 });
        Assert.Null(await Verdicts.WriteAsync(Verdict(harmful[0], ScanStatus.Infected), Ct));
        Guid[] late = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = harmful[0], MediaType = "image/webp" });
        long rev = await LastRevAsync(conversation);
        Assert.Null(await Verdicts.WriteAsync(Verdict(late[0], ScanStatus.Clean), Ct));
        Assert.Equal((byte)ScanStatus.Infected, await StateAsync(late[0]));
        Assert.Equal(rev, await LastRevAsync(conversation));
        Assert.Equal(0, await fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM attachments WHERE id = @a AND has_preview = 1;",
            Ct,
            new SqlParameter("@a", MessageIdStorage.ToBytes(harmful[0]))));
    }

    /// <summary>
    /// m4-files-integration B4 and B3: a cancelled (condemned) thumbnail never gives its file a preview, by its own verdict
    /// or by its file's; a not-scanned thumbnail gives one (the preview route applies K5 to it); a file that could not be
    /// scanned has none.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task A_cancelled_thumbnail_gives_no_preview_a_not_scanned_one_does_and_a_failed_file_has_none()
    {
        (Guid conversation, Guid sender, _) = await GroupAsync("thumb-cancel-");
        static SqlParameter Id(Guid id) => new("@a", MessageIdStorage.ToBytes(id));
        Task<int> PreviewAsync(Guid file) =>
            fixture.ScalarAsync<int>("SELECT COUNT(*) FROM attachments WHERE id = @a AND has_preview = 1;", Ct, Id(file));

        // The thumbnail is cancelled (condemned) while its row still exists: neither verdict turns the flag on.
        Guid[] file = await SeedAsync(new FileMessageSeed.Row(conversation, sender) { MediaType = "image/png", Width = 10, Height = 10 });
        Guid[] thumbnail = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = file[0], MediaType = "image/webp" });
        await ExecuteAsync("UPDATE attachments SET deleted_at = SYSUTCDATETIME() WHERE id = @a;", Id(thumbnail[0]));
        Assert.Null(await Verdicts.WriteAsync(Verdict(thumbnail[0], ScanStatus.Clean), Ct));
        Assert.Null(await Verdicts.WriteAsync(Verdict(file[0], ScanStatus.Clean), Ct));
        Assert.Equal(0, await PreviewAsync(file[0]));

        // A not-scanned thumbnail of a clean file gives the preview.
        Guid[] second = await SeedAsync(new FileMessageSeed.Row(conversation, sender) { MediaType = "image/png", Width = 10, Height = 10 });
        Guid[] unscanned = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = second[0], MediaType = "image/webp" });
        Assert.Null(await Verdicts.WriteAsync(Verdict(unscanned[0], ScanStatus.Skipped, ScanDetail.NoProof), Ct));
        Assert.Null(await Verdicts.WriteAsync(Verdict(second[0], ScanStatus.Clean), Ct));
        Assert.Equal(1, await PreviewAsync(second[0]));

        // A file that could not be scanned loses the preview its clean thumbnail gave it.
        Guid[] third = await SeedAsync(new FileMessageSeed.Row(conversation, sender) { MediaType = "image/png", Width = 10, Height = 10 });
        Guid[] clean = await SeedAsync(
            new FileMessageSeed.Row(conversation, sender) { Kind = AttachmentKind.Thumbnail, ThumbnailOf = third[0], MediaType = "image/webp" });
        Assert.Null(await Verdicts.WriteAsync(Verdict(clean[0], ScanStatus.Clean), Ct));
        Assert.Equal(1, await PreviewAsync(third[0]));
        Assert.Null(await Verdicts.WriteAsync(Verdict(third[0], ScanStatus.Failed, ScanDetail.ScannerError), Ct));
        Assert.Equal(0, await PreviewAsync(third[0]));
    }

    /// <summary>
    /// The Welcome's file policy (docs/protocol.md "Düzey 4 (T14)"): a change reaches the first handshake after a quiet
    /// period instead of an old snapshot being announced while a background refresh runs.
    /// </summary>
    [RequiresSqlServerFact]
    public async Task The_announced_file_policy_is_never_older_than_the_protocol_allows()
    {
        const string Upsert =
            "MERGE file_policy AS p USING (SELECT 1 AS id) AS s ON p.id = s.id " +
            "WHEN NOT MATCHED THEN INSERT (id, max_file_bytes, blocked_extensions, allow_unscanned_download, updated_at) VALUES (1, @max, '', 0, SYSUTCDATETIME()) " +
            "WHEN MATCHED THEN UPDATE SET max_file_bytes = @max;";
        await ExecuteAsync(Upsert, new SqlParameter("@max", 1_000_000L));
        var limits = new PolicyWelcomeFileLimits(
            new FilePolicyReader(fixture.Resolve<SqlConnectionSource>(), fixture.Clock),
            fixture.Clock,
            NullLogger<PolicyWelcomeFileLimits>.Instance);
        Assert.Equal(1_000_000L, (await limits.GetAsync(Ct)).MaxFileBytes);

        await ExecuteAsync(Upsert, new SqlParameter("@max", 2_000_000L));
        fixture.Clock.Advance(PolicyWelcomeFileLimits.ServeFor);
        Assert.Equal(2_000_000L, (await limits.GetAsync(Ct)).MaxFileBytes);
        await ExecuteAsync("DELETE FROM file_policy;");
    }

    /// <summary>
    /// Edit (M4): a file message's caption may be emptied and its attachments stay; an empty body is refused for any other
    /// message (5b); the fit of an edit and of a reaction counts the attachments (one formula).
    /// </summary>
    [RequiresSqlServerFact]
    public async Task An_edit_keeps_the_attachments_and_the_fit_counts_them()
    {
        (Guid conversation, Guid sender, Guid other) = await GroupAsync("edit-");
        Guid[] ids = await SeedAsync(new FileMessageSeed.Row(conversation, sender));
        ChatMessageRecord file = (await Writer.AppendAsync(FileSend(conversation, sender, "caption", ids[0]), Ct)).Message!;
        ChatMessageRecord text = (await Writer.AppendAsync(new ChatAppendRequest(conversation, sender, Guid.NewGuid(), "text", null), Ct)).Message!;

        MessageWriteResult emptied = await Writer.EditAsync(Edit(conversation, file.Id, sender, string.Empty, 10_000), Ct);
        Assert.Equal(MessageWriteStatus.Written, emptied.Status);
        Assert.Equal(string.Empty, emptied.Message!.Body);
        Assert.Equal(file.Attachments, emptied.Message.Attachments);
        Assert.Equal(MessageWriteStatus.BodyRequired, (await Writer.EditAsync(Edit(conversation, text.Id, sender, string.Empty, 10_000), Ct)).Status);

        // 5b comes after the message step: a message the caller cannot see is still NOT_FOUND.
        Assert.Equal(MessageWriteStatus.MessageNotFound, (await Writer.EditAsync(Edit(conversation, Guid.CreateVersion7(), sender, string.Empty, 10_000), Ct)).Status);

        // A bound the text alone meets but the text and one attachment do not.
        int bound = MessageStateSize.AttachmentUnits(1) + 2;
        Assert.Equal(MessageWriteStatus.Written, (await Writer.EditAsync(Edit(conversation, text.Id, sender, "abc", bound), Ct)).Status);
        Assert.Equal(MessageWriteStatus.TooLarge, (await Writer.EditAsync(Edit(conversation, file.Id, sender, "abc", bound), Ct)).Status);
        Assert.Equal(
            MessageWriteStatus.TooLarge,
            (await Writer.ReactAsync(new ReactionWriteRequest(conversation, file.Id, other, "👍", Add: true, 20, MessageStateSize.AttachmentUnits(1) - 1, Now), Ct)).Status);
        Assert.Equal(
            MessageWriteStatus.Written,
            (await Writer.ReactAsync(new ReactionWriteRequest(conversation, file.Id, other, "👍", Add: true, 20, MessageStateSize.AttachmentUnits(1), Now), Ct)).Status);
    }

    private static ChatAppendRequest FileSend(Guid conversation, Guid sender, string body, params Guid[] attachments) =>
        new(conversation, sender, Guid.NewGuid(), body, null, AttachmentIds: attachments);

    private MessageEditRequest Edit(Guid conversation, Guid message, Guid editor, string body, int maxUnits) =>
        new(conversation, message, editor, body, null, Now, 0, new EveryoneMentionRule(100, ConversationRoleRequirement.Nobody), maxUnits);

    private AttachmentVerdict Verdict(Guid attachment, ScanStatus state, ScanDetail? detail = null) =>
        new(attachment, state, detail, null, "test-node", fixture.Clock.GetUtcNow());

    private Task<Guid[]> SeedAsync(params FileMessageSeed.Row[] rows) =>
        FileMessageSeed.InsertAsync(fixture.ConnectionString, Now, Ct, rows);

    private async Task<(Guid Conversation, Guid Sender, Guid Other)> GroupAsync(string prefix, Guid? sender = null)
    {
        Guid[] users = await fixture.CreateUsersAsync(2, prefix, Ct);
        Guid owner = sender ?? users[0];
        GroupCreateResult created = await fixture.Resolve<IConversationWriter>().CreateGroupAsync(
            new GroupCreateRequest(owner, Guid.NewGuid(), [users[1]], "files"),
            Ct);
        Assert.Equal(CreateStatus.Created, created.Status);
        return (created.Conversation!.Id, owner, users[1]);
    }

    private Task<long> LastSeqAsync(Guid conversation) =>
        fixture.ScalarAsync<long>("SELECT last_seq FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversation));

    private Task<long> LastRevAsync(Guid conversation) =>
        fixture.ScalarAsync<long>("SELECT last_rev FROM conversations WHERE id = @c;", Ct, new SqlParameter("@c", conversation));

    private Task<int> PublishJobsAsync(Guid conversation) =>
        fixture.ScalarAsync<int>(
            "SELECT COUNT(*) FROM jobs WHERE type = @t AND payload LIKE @p;",
            Ct,
            new SqlParameter("@t", FileJobs.VerdictPublishJobType),
            new SqlParameter("@p", "%\"conversationId\":\"" + conversation.ToString("N") + "\"%"));

    private Task<byte> StateAsync(Guid attachment) =>
        fixture.ScalarAsync<byte>("SELECT scan_status FROM attachments WHERE id = @a;", Ct, new SqlParameter("@a", MessageIdStorage.ToBytes(attachment)));

    private async Task ExecuteAsync(string sql, params SqlParameter[] parameters)
    {
        await using SqlConnection connection = await fixture.OpenAsync(Ct);
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.AddRange(parameters);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
