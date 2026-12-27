using System.Text.Json;
using Optimisarr.Core.Verification;

namespace Optimisarr.Tests;

// Work folded into a single FFmpeg pass must yield the same evidence as the separate passes did.
public sealed class OnePassVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "optimisarr-one-pass-" + Guid.NewGuid().ToString("N"));

    public OnePassVerificationTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private static QualityMeasurementContext Window(int start) => new(320, 180, false, false,
        ReferenceStartSeconds: start, DistortedStartSeconds: start, MeasureDurationSeconds: 40,
        ReferenceFrameRate: 25, PairFramesByNumber: true, ModelVersion: "vmaf_v0.6.1");

    private string File_(string name, string content)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private string Tool(string script)
    {
        var path = File_("fake-ffmpeg", TestPython.Shebang + script + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    [PosixTheory]
    [InlineData("frame=42\\nprogress=end", 42)]
    [InlineData("frame=42\\ndup_frames=1\\nprogress=end", null)]
    [InlineData("frame=42\\ndrop_frames=1\\nprogress=end", null)]
    [InlineData("frame=42\\nprogress=continue", null)]
    public async Task A_healthy_decode_reports_its_picture_count_only_when_complete(string progress, int? expected)
    {
        var result = await new DecodeHealthCheck(Tool($"print('{progress}')"))
            .CheckAsync(File_("candidate", "x"), CancellationToken.None);

        Assert.True(result.Healthy, result.Error);
        Assert.Equal(expected, result.DecodedFrames);
    }

    [Fact]
    public void The_local_frame_count_is_not_part_of_the_worker_contract() =>
        Assert.DoesNotContain("decodedFrames",
            JsonSerializer.Serialize(DecodeHealthResult.Ok with { DecodedFrames = 5 }), StringComparison.OrdinalIgnoreCase);

    [PosixFact]
    public async Task A_known_alignment_is_reused_instead_of_probed_again()
    {
        var runs = Path.Combine(_root, "runs");
        var tool = Tool($$$$"""
            import sys,re,json
            open({{{{JsonSerializer.Serialize(runs)}}}},'a').write('x')
            log=re.search(r'log_path=([^:]+)',sys.argv[sys.argv.index('-lavfi')+1]).group(1).strip("'")
            json.dump({'frames':[{'frameNum':i,'metrics':{'vmaf':96}} for i in range(0,1000,5)],'pooled_metrics':{'vmaf':{'mean':96,'harmonic_mean':96,'min':96}}},open(log,'w'))
            """);
        var context = Window(100) with { DistortedStartSeconds = null, PairFramesByNumber = false, DistortedIsCutClip = true };
        var (source, sample) = (File_("source", "x"), File_("sample", "x"));
        var service = new QualityScoreService(tool);

        var first = await service.MeasureAsync(source, sample, context, CancellationToken.None);
        Assert.True(first.Measured, first.Error);
        Assert.NotNull(first.DistortedShiftToken);
        Assert.Equal(4, File.ReadAllText(runs).Length);

        var second = await service.MeasureAsync(source, sample,
            context with { DistortedShiftToken = first.DistortedShiftToken }, CancellationToken.None);
        Assert.True(second.Measured, second.Error);
        Assert.Equal(5, File.ReadAllText(runs).Length);
    }

    [Fact]
    public void Known_picture_times_reach_the_same_frames_by_seeking()
    {
        var times = Enumerable.Range(0, 5_000).Select(i => i / 25.0).ToArray();
        // The candidate shows every picture 40 ms later: frame numbers, not times, decide the pairs.
        var context = Window(100) with { ReferenceFrameTimes = times, DistortedFrameTimes = [.. times.Select(t => t + 0.04)] };

        var command = QualityScoreCommandBuilder.Build("candidate", "source", "log.json", context, 4);
        var arguments = string.Join(' ', command.Arguments);

        // Frame 2,500 starts the window; decoding starts 240 pictures earlier, half-way between two.
        Assert.Matches("-seek_timestamp 1 -ss 90.42 .*-i candidate .*-seek_timestamp 1 -ss 90.38 .*-i source", arguments);
        Assert.Equal(2, command.FilterGraph.Split("trim=start_frame=240:end_frame=1240,").Length - 1);
    }

    [Fact]
    public void A_window_near_the_start_is_decoded_without_a_seek()
    {
        var times = Enumerable.Range(0, 5_000).Select(i => i / 25.0).ToArray();
        var command = QualityScoreCommandBuilder.Build("candidate", "source", "log.json",
            Window(4) with { ReferenceFrameTimes = times, DistortedFrameTimes = times }, 4);

        Assert.DoesNotContain("-ss", command.Arguments);
        Assert.Contains("trim=start_frame=100:end_frame=1100,", command.FilterGraph);
    }

    [Theory]
    [InlineData("0.08,0,1\n0,0.04,1\n0.04,0.08,1", true)]
    [InlineData("0,0,1\nN/A,0.04,1", false)]
    [InlineData("0,0,1\n0,0.04,1", false)]
    public void Picture_times_are_kept_only_when_each_is_known_and_distinct(string packets, bool known)
    {
        var times = PacketTimestampParser.Parse(packets).PresentationTimes;

        Assert.Equal(known ? [0, 0.04, 0.08] : null, times);
    }
}
