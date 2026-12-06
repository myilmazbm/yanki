using System.Globalization;
using System.Text.Json;
using Yanki.Core.Data;

namespace Yanki.Core.Files;

/// <summary>
/// M4 (docs/data-model.md "Dosyalar (M4)", "Dalga 1'in dikişleri"): the two jobs that cross file-package borders, their
/// names, dedupe keys and payloads, in one place. <c>file-check</c> is enqueued by the upload's complete
/// (m4-files-upload) and handled on a <c>worker</c> node by the scan (m4-files-scan); <c>file-verdict-publish</c> is
/// written by <see cref="IAttachmentVerdictWriter.WriteAsync"/> itself, in the transaction that takes the revision (the
/// same row, key and payload as <see cref="EnqueueVerdictPublishAsync"/>), and handled on an <c>api</c> node by
/// <see cref="IAttachmentVerdictPublisher"/> (plan T10 "Yayın"). Payloads carry ids and numbers only.
/// </summary>
public static class FileJobs
{
    /// <summary><c>jobs.type</c> of the job after a complete: check the parts, hash the file, scan it when scanning is on.</summary>
    public const string CheckJobType = "file-check";

    /// <summary><c>jobs.type</c> of the hand-over of a written verdict's publication to an <c>api</c> node.</summary>
    public const string VerdictPublishJobType = "file-verdict-publish";

    private const string AttachmentIdProperty = "attachmentId";
    private const string ConversationIdProperty = "conversationId";
    private const string MessageIdProperty = "messageId";
    private const string RevProperty = "rev";

    /// <summary>The check job's single-flight key: <c>file-check:{id:N}</c>.</summary>
    public static string CheckDedupeKey(Guid attachmentId) =>
        string.Create(CultureInfo.InvariantCulture, $"{CheckJobType}:{attachmentId:N}");

    /// <summary>The check job's payload: the attachment's id and nothing else.</summary>
    public static string CheckPayload(Guid attachmentId) =>
        JsonSerializer.Serialize(new Dictionary<string, string> { [AttachmentIdProperty] = attachmentId.ToString("N", CultureInfo.InvariantCulture) });

    /// <summary>Reads a check job's payload; false when it is not one <see cref="CheckPayload"/> wrote.</summary>
    public static bool TryReadCheckPayload(string payload, out Guid attachmentId)
    {
        attachmentId = Guid.Empty;
        if (!TryParse(payload, out JsonElement root))
        {
            return false;
        }

        return TryGetGuid(root, AttachmentIdProperty, out attachmentId);
    }

    /// <summary>
    /// Enqueues the check job of a completed upload, or finds the one still pending or running (the dedupe key): a
    /// repeated complete enqueues nothing new.
    /// </summary>
    public static Task<Guid> EnqueueCheckAsync(IJobQueue jobs, Guid attachmentId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.EnqueueAsync(
            CheckJobType,
            CheckPayload(attachmentId),
            runAt: null,
            CheckDedupeKey(attachmentId),
            IJobQueue.DefaultMaxAttempts,
            cancellationToken);
    }

    /// <summary>The publish job's single-flight key: <c>file-verdict-publish:{messageId:N}:{rev}</c>.</summary>
    public static string VerdictPublishDedupeKey(VerdictPublication publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return string.Create(CultureInfo.InvariantCulture, $"{VerdictPublishJobType}:{publication.MessageId:N}:{publication.Rev}");
    }

    /// <summary>The publish job's payload: the conversation, the message and the revision to publish.</summary>
    public static string VerdictPublishPayload(VerdictPublication publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [ConversationIdProperty] = publication.ConversationId.ToString("N", CultureInfo.InvariantCulture),
            [MessageIdProperty] = publication.MessageId.ToString("N", CultureInfo.InvariantCulture),
            [RevProperty] = publication.Rev.ToString(CultureInfo.InvariantCulture),
        });
    }

    /// <summary>Reads a publish job's payload; null when it is not one <see cref="VerdictPublishPayload"/> wrote.</summary>
    public static VerdictPublication? TryReadVerdictPublishPayload(string payload)
    {
        if (!TryParse(payload, out JsonElement root)
            || !TryGetGuid(root, ConversationIdProperty, out Guid conversationId)
            || !TryGetGuid(root, MessageIdProperty, out Guid messageId)
            || !root.TryGetProperty(RevProperty, out JsonElement revElement)
            || revElement.ValueKind != JsonValueKind.String
            || !long.TryParse(revElement.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out long rev)
            || rev < 1)
        {
            return null;
        }

        return new VerdictPublication(conversationId, messageId, rev);
    }

    /// <summary>
    /// Enqueues the hand-over of a publication to an <c>api</c> node. A verdict's caller never needs it (the verdict's
    /// write commits this job with its revision); a repeat finds that job by its key while it is pending.
    /// </summary>
    public static Task<Guid> EnqueueVerdictPublishAsync(IJobQueue jobs, VerdictPublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.EnqueueAsync(
            VerdictPublishJobType,
            VerdictPublishPayload(publication),
            runAt: null,
            VerdictPublishDedupeKey(publication),
            IJobQueue.DefaultMaxAttempts,
            cancellationToken);
    }

    /// <summary>
    /// After a direct publication of <paramref name="publication"/> succeeded: completes the publication job the verdict's
    /// write committed for the same revision, unless a node has already claimed it (then that node publishes the same
    /// revision once more, which is harmless). Returns true when the job was completed here and will not run.
    /// </summary>
    public static Task<bool> CompleteVerdictPublishAsync(IJobQueue jobs, VerdictPublication publication, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        return jobs.CompletePendingAsync(VerdictPublishDedupeKey(publication), cancellationToken);
    }

    private static bool TryParse(string payload, out JsonElement root)
    {
        root = default;
        if (string.IsNullOrEmpty(payload))
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            root = document.RootElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetGuid(JsonElement root, string property, out Guid value)
    {
        value = Guid.Empty;
        return root.TryGetProperty(property, out JsonElement element)
            && element.ValueKind == JsonValueKind.String
            && Guid.TryParseExact(element.GetString(), "N", out value);
    }
}
