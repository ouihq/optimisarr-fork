using Optimisarr.Core.Library;
using Optimisarr.Core.Verification;
using Optimisarr.Core.Workers;

namespace Optimisarr.Tests;

public sealed class MediaInputRestrictionTests
{
    [Fact]
    public void Local_media_inputs_are_restricted_and_portable_ones_are_left_alone()
    {
        var local = MediaThumbnail.ImageThumbnailArguments("/media/a.jpg", 100).ToList();
        Assert.True(local.IndexOf("-protocol_whitelist") is >= 0 and var at && at < local.IndexOf("-i"));
        Assert.Contains("-format_whitelist", MediaThumbnail.CoverArtArguments("/media/a.flac"));
        Assert.Contains("-format_whitelist", MediaThumbnail.FrameArguments("/media/a.mkv", TimeSpan.Zero));
        Assert.Contains("pipe", MediaThumbnail.DownscaleArguments(100));
        Assert.Empty(MediaProbeService.InputRestrictions(WorkerProtocol.InputPlaceholder));
    }

    [Fact]
    public void Verification_restricts_every_media_file_it_opens_and_no_placeholder()
    {
        Restricted(DecodeHealthCheck.BuildArguments("/media/a.mkv"));
        Restricted(FramePairing.HardwareCountArguments("/media/a.mkv", VmafAcceleration.Cuda)!);
        Restricted(ImageComparisonReferenceService.BuildArguments("/media/a.heic", "/work/a.png"));
        Restricted(ImageComparisonReferenceService.BuildArguments("/media/a.heic", "/work/a.png", 0));
        Restricted(ImagePerceptualQualityService.BuildHeifDecodeArguments("/media/a.heic", "/work/a.png", null, "rgb24"));
        Restricted(ImageQualityCommandBuilder.Build("/work/a.webp", "/media/a.jpg", "/work/log", new(10, 10, false)).Arguments);
        Restricted(KeptAudioCommandBuilder.DecodedDigest("/media/a.flac", null));
        Restricted(KeptAudioCommandBuilder.PacketDigests("/media/a.mp3"));
        Restricted(QualityScoreCommandBuilder.Build("/work/a.mkv", "/media/a.mkv", "/work/vmaf.json",
            new QualityMeasurementContext(1920, 1080, ReferenceIsHdr: false, HdrConvertedToSdr: false)
            { ModelVersion = QualityScoreCommandBuilder.ModelVersionFor(1920, 1080, referenceIsHdr: true) }, threads: 2).Arguments);
        Assert.Contains("-protocol_whitelist", FramePairing.CountArguments("/media/a.mkv"));
        Assert.Contains("-protocol_whitelist", TimestampIntegrityCheck.Arguments("/media/a.mkv", "V:0", false));
        Assert.DoesNotContain("-protocol_whitelist", DecodeHealthCheck.BuildArguments("{{distorted}}"));
    }

    // Input options apply to the next -i only, so every one needs its own.
    private static void Restricted(IReadOnlyList<string> arguments)
    {
        var from = 0;
        var inputs = 0;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] != "-i") continue;
            var options = arguments.Skip(from).Take(index - from).ToList();
            Assert.Contains("-protocol_whitelist", options);
            Assert.Contains("-format_whitelist", options);
            from = index + 2;
            inputs++;
        }
        Assert.True(inputs > 0);
    }
}
