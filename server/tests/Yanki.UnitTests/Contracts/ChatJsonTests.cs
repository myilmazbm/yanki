using System.Text.Json;
using Yanki.Server.Endpoints.Chat;

namespace Yanki.UnitTests.Contracts;

/// <summary>
/// HTTP times are the same text as the WebSocket's Timestamp JSON (one message, one form on every path),
/// and the documented problem codes are exactly the frozen code strings.
/// </summary>
public sealed class ChatJsonTests
{
    private static readonly JsonSerializerOptions TimestampOptions = new() { Converters = { new ChatTimestampConverter() } };

    [Theory]
    [InlineData(0L, "2026-11-28T09:00:00Z")]
    [InlineData(1_230_000L, "2026-11-28T09:00:00.123Z")]
    [InlineData(1_234_560L, "2026-11-28T09:00:00.123456Z")]
    [InlineData(1_234_567L, "2026-11-28T09:00:00.123456700Z")]
    public void Times_are_written_as_timestamp_json(long ticks, string expected)
    {
        var value = new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(3)).AddTicks(ticks);

        Assert.Equal(expected, ChatTimestampConverter.Format(value));
    }

    [Fact]
    public void A_message_dto_writes_both_times_in_timestamp_form_and_reads_them_back()
    {
        var created = new DateTimeOffset(2026, 11, 28, 9, 0, 0, 123, TimeSpan.Zero);
        var dto = new ChatMessageDto(Guid.Empty, Guid.Empty, 1, Guid.Empty, Guid.Empty, created, Rev: 1, DeletedAt: created.AddSeconds(1));

        string json = JsonSerializer.Serialize(dto, JsonSerializerOptions.Web);

        Assert.Contains("\"createdAt\":\"2026-11-28T09:00:00.123Z\"", json, StringComparison.Ordinal);
        Assert.Contains("\"deletedAt\":\"2026-11-28T09:00:01.123Z\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("deletedAt", JsonSerializer.Serialize(dto with { DeletedAt = null }, JsonSerializerOptions.Web), StringComparison.Ordinal);
        Assert.Equal(dto, JsonSerializer.Deserialize<ChatMessageDto>(json, JsonSerializerOptions.Web));
    }

    [Theory]
    [InlineData("\"2026-11-28T09:00:00Z\"", "2026-11-28T09:00:00Z")]
    [InlineData("\"2026-11-28T12:00:00.5+03:00\"", "2026-11-28T09:00:00.500Z")]
    public void A_time_with_z_or_an_offset_is_read(string json, string expected)
    {
        Assert.Equal(expected, ChatTimestampConverter.Format(JsonSerializer.Deserialize<DateTimeOffset>(json, TimestampOptions)));
    }

    [Theory]
    [InlineData("\"2026-11-28T09:00:00\"")]
    [InlineData("\"2026-11-28\"")]
    [InlineData("\"\"")]
    [InlineData("0")]
    public void A_time_without_z_or_an_offset_is_refused_not_read_as_local_time(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<DateTimeOffset>(json, TimestampOptions));
    }

    [Fact]
    public void Every_documented_problem_code_is_a_frozen_code_string()
    {
        string[] frozen =
        [
            ChatProblems.Codes.Unauthenticated, ChatProblems.Codes.BadRequest, ChatProblems.Codes.Forbidden,
            ChatProblems.Codes.NotFound, ChatProblems.Codes.Conflict, ChatProblems.Codes.LimitExceeded,
            ChatProblems.Codes.RateLimited, ChatProblems.Codes.Unavailable, ChatProblems.Codes.Internal,

            // M4 (m4-contracts): the file codes, HTTP only.
            ChatProblems.Codes.FileTypeBlocked, ChatProblems.Codes.PartDigestMismatch, ChatProblems.Codes.PartsMissing,
            ChatProblems.Codes.UploadExpired, ChatProblems.Codes.FileUnavailable,
        ];

        string[] documented = Enum.GetValues<ChatProblemCode>()
            .Select(static code => JsonSerializer.Serialize(new ChatProblem("t", 400, code), JsonSerializerOptions.Web))
            .Select(static json => JsonDocument.Parse(json).RootElement.GetProperty("code").GetString()!)
            .ToArray();

        Assert.Equal(frozen, documented);
    }
}
