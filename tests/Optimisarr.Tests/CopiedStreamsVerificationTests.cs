using Optimisarr.Core.Verification;
using Optimisarr.Api.Queue;
using Optimisarr.Core.Domain;
using Optimisarr.Core.Rules;

namespace Optimisarr.Tests;

public sealed class CopiedStreamsVerificationTests
{
    private static readonly OriginalSnapshot Copy = new("/a.mkv", 1, 1, 1, 0, false, false, VideoReencoded: false);

    [Fact]
    public void Only_a_job_that_copies_picture_and_sound_is_compared_by_checksum()
    {
        Assert.True(Copy.CopiesStreams);
        Assert.False((Copy with { VideoReencoded = true }).CopiesStreams);
        Assert.False((Copy with { AudioReencoded = true }).CopiesStreams);
        Assert.False((Copy with { AudioFiltered = true }).CopiesStreams);
        Assert.False((Copy with { Kind = MediaKind.Audio }).CopiesStreams);
    }

    [Fact]
    public void Removed_audio_is_left_out_of_the_original_checksum()
    {
        var arguments = string.Join(' ', DecodeHealthCheck.HashArguments("film.mkv", [1, 3]));

        Assert.Contains("-map 0:V -map 0:a? -map -0:a:1 -map -0:a:3 -c copy -copyinkf -f streamhash", arguments);
    }

    [Fact]
    public void Track_cleanup_may_end_slightly_larger_but_a_conversion_may_not()
    {
        Assert.False(QueueDispatcher.SizePolicyFor(RuleProfile.TrackCleanup, VerificationPolicy.Default).RequireSizeReduction);
        Assert.True(QueueDispatcher.SizePolicyFor(RuleProfile.ExperimentalAv1, VerificationPolicy.Default).RequireSizeReduction);
    }

    [Fact]
    public async Task No_checksum_means_no_shortcut() =>
        Assert.Null(await new DecodeHealthCheck("/no-media-tool-is-installed").HashStreamsAsync("film.mkv", null, default));
}
