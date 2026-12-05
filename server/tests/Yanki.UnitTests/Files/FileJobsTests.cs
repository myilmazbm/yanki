using Yanki.Core.Files;

namespace Yanki.UnitTests.Files;

/// <summary>The two cross-package jobs (FileJobs): the dedupe key's form and the payloads' round trip.</summary>
public sealed class FileJobsTests
{
    [Fact]
    public void The_check_job_carries_the_attachment_id_and_dedupes_on_it()
    {
        var id = Guid.Parse("0193a5b0-7c1e-7d2a-9f00-123456789abc");

        Assert.Equal("file-check:0193a5b07c1e7d2a9f00123456789abc", FileJobs.CheckDedupeKey(id));
        Assert.True(FileJobs.TryReadCheckPayload(FileJobs.CheckPayload(id), out Guid read));
        Assert.Equal(id, read);
        Assert.False(FileJobs.TryReadCheckPayload("{}", out _));
    }

    [Fact]
    public void The_publish_job_round_trips_its_publication()
    {
        var publication = new VerdictPublication(Guid.NewGuid(), Guid.NewGuid(), 42);

        Assert.Equal(publication, FileJobs.TryReadVerdictPublishPayload(FileJobs.VerdictPublishPayload(publication)));
        Assert.Null(FileJobs.TryReadVerdictPublishPayload("not json"));
    }
}
