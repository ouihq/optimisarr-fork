using System.Text;
using Optimisarr.Api.Queue;
using Optimisarr.Core.Domain;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Core.Rules;

namespace Optimisarr.Tests;

public sealed class SubtitleFilesTests
{
    private static readonly RuleSettings Save = RuleProfileDefaults.For(RuleProfile.ConservativeHevc) with { SaveSubtitleFiles = true };
    private static readonly RuleSettings SaveAndRemove = Save with { RemoveSavedSubtitles = true };
    private static readonly RuleSettings Cleanup =
        RuleProfileDefaults.For(RuleProfile.TrackCleanup) with { SaveSubtitleFiles = true, RemoveSavedSubtitles = true };

    private static MediaProperties Film(IReadOnlyList<string?>? languages, IReadOnlyList<string?>? codecs) => new(
        "matroska,webm", "h264", 1920, 1080, 5_000_000_000, false, "Movies/Film.mkv", SubtitleTrackCount: 2,
        SubtitleLanguages: languages) { SubtitleCodecs = codecs };

    private static TranscodeSpec Resolve(RuleSettings rules, string?[] languages, string?[] codecs, string?[]? roles = null) =>
        TranscodeSpecResolver.Resolve(rules, "/in/a.mkv", "a.mkv", "/work", false, 24, null,
            sourceSubtitleLanguages: languages, sourceSubtitleCodecs: codecs, sourceSubtitleRoles: roles);

    [Fact]
    public void Only_text_formats_are_saved_and_styled_ones_keep_their_format()
    {
        string?[] codecs = ["subrip", "mov_text", "webvtt", "ass", "ssa", "hdmv_pgs_subtitle", "dvd_subtitle", "dvb_subtitle", "dvb_teletext", null];

        var spec = Resolve(SaveAndRemove, new string?[codecs.Length], codecs);

        Assert.Equal(
            [(0, "srt", false), (1, "srt", true), (2, "srt", true), (3, "ass", false), (4, "ass", false)],
            spec.SubtitleFiles!.Select(file => (file.TrackIndex, file.Extension, file.ConvertToSrt)));
        Assert.Equal([0, 1, 2, 3, 4], spec.RemoveSubtitleStreamIndexes);
    }

    [Fact]
    public void Saving_without_removing_leaves_every_track_in_the_video()
    {
        var spec = Resolve(Save, ["eng", "fra"], ["subrip", "ass"]);

        Assert.Equal(2, spec.SubtitleFiles!.Count);
        Assert.Null(spec.RemoveSubtitleStreamIndexes);
    }

    [Fact]
    public void Nothing_is_saved_or_removed_by_default_or_when_only_removal_is_on()
    {
        foreach (var rules in new[] { Save with { SaveSubtitleFiles = false }, SaveAndRemove with { SaveSubtitleFiles = false } })
        {
            var spec = Resolve(rules, ["eng"], ["subrip"]);
            Assert.Null(spec.SubtitleFiles);
            Assert.Null(spec.RemoveSubtitleStreamIndexes);
        }
    }

    [Fact]
    public void A_language_list_saves_only_those_languages_and_leaves_an_unknown_one_in_the_video()
    {
        var spec = Resolve(SaveAndRemove with { SaveSubtitleLanguages = ["fra"] }, ["eng", "fre", null], ["subrip", "subrip", "subrip"]);

        Assert.Equal([1], spec.SubtitleFiles!.Select(file => file.TrackIndex));
        Assert.Equal([1], spec.RemoveSubtitleStreamIndexes);
    }

    [Fact]
    public void A_track_the_kept_languages_drop_is_still_saved_and_an_image_track_follows_only_that_rule()
    {
        var spec = Resolve(Save with { KeepSubtitleLanguages = ["eng"] },
            ["eng", "fra", "fra", "eng"], ["subrip", "subrip", "hdmv_pgs_subtitle", "hdmv_pgs_subtitle"]);

        Assert.Equal([0, 1], spec.SubtitleFiles!.Select(file => file.TrackIndex));
        Assert.Equal([1, 2], spec.RemoveSubtitleStreamIndexes);

        var both = Resolve(SaveAndRemove with { KeepSubtitleLanguages = ["eng"] },
            ["eng", "fra", "fra", "eng"], ["subrip", "subrip", "hdmv_pgs_subtitle", "hdmv_pgs_subtitle"]);
        Assert.Equal([0, 1, 2], both.RemoveSubtitleStreamIndexes);
    }

    [Fact]
    public void Codecs_that_do_not_line_up_with_the_languages_save_and_remove_nothing()
    {
        Assert.Empty(SubtitleFiles.SavedTracks(["eng", "fra"], ["subrip"], SaveAndRemove));
        Assert.Empty(SubtitleFiles.Removals(["eng", "fra"], null, SaveAndRemove));
    }

    [Theory]
    [InlineData("eng", null, "/films/Movie.en.srt")]
    [InlineData("ger", null, "/films/Movie.de.srt")]
    [InlineData("eng", "forced", "/films/Movie.en.forced.srt")]
    [InlineData("eng", "sdh", "/films/Movie.en.sdh.srt")]
    [InlineData("eng", "commentary", "/films/Movie.en.commentary.srt")]
    [InlineData("fil", null, "/films/Movie.fil.srt")]
    [InlineData(null, null, "/films/Movie.srt")]
    [InlineData("und", "forced", "/films/Movie.forced.srt")]
    public void Names_follow_the_video_and_use_the_code_players_expect(string? language, string? role, string expected)
    {
        var file = Assert.Single(Resolve(Save, [language], ["subrip"], [role]).SubtitleFiles!);

        Assert.Equal(expected, SubtitleFiles.PathFor("/films/Movie.mkv", file, 1).Replace('\\', '/'));
    }

    [Fact]
    public void One_command_reads_the_source_once_and_copies_what_needs_no_conversion()
    {
        var plan = new SubtitleFilePlan(
            [new(0, ".en", "srt", false), new(2, ".fr", "srt", true), new(3, ".de", "ass", false)], 0.25);

        var arguments = SubtitleFiles.BuildArguments("/films/-odd name.mkv", plan, ["/t/0", "/t/1", "/t/2"]);

        Assert.Equal(
            ["-hide_banner", "-nostdin", "-nostats", "-v", "error", "-xerror", "-n", "-itsoffset", "0.25",
             .. MediaProbeService.InputRestrictions("/films/-odd name.mkv"), "-i", "/films/-odd name.mkv",
             "-map", "0:s:0", "-c:s", "copy", "-f", "srt", "/t/0",
             "-map", "0:s:2", "-c:s", "subrip", "-f", "srt", "/t/1",
             "-map", "0:s:3", "-c:s", "copy", "-f", "ass", "/t/2"],
            arguments);
    }

    [Theory]
    [InlineData("/work/a.mp4", "hevc", null, 0.391)]
    [InlineData("/work/a.mkv", "hevc", null, 0)]
    [InlineData("/work/a.mp4", null, null, 0)]
    [InlineData("/work/a.mp4", "hevc", 30, 0)]
    public void Saved_subtitles_shift_only_when_the_encode_does(string output, string? codec, int? clip, double expected)
    {
        var spec = new TranscodeSpec("/in/a.ts", output, codec, 23, "medium", false) { InputTimestampOffsetSeconds = 0.391, ClipSeconds = clip };

        Assert.Equal(expected, FfmpegCommandBuilder.AppliedInputOffset(spec));
        Assert.Equal(expected != 0, FfmpegCommandBuilder.Build(spec).Contains("-itsoffset"));
    }

    [Theory]
    [InlineData("1\n00:00:01,000 --> 00:00:02,000\nHello\n", "srt", null)]
    [InlineData("1\r\n00:00:01,000 --> 00:00:02,000\r\nHello\r\n", "srt", null)]
    [InlineData("[Events]\r\nDialogue: 0,0:00:01.00,0:00:02.00,Default,,0,0,0,,Hi\r\n", "ass", null)]
    [InlineData("", "srt", "it is empty")]
    [InlineData("not a subtitle", "srt", "it holds no readable subtitle lines")]
    [InlineData("[Script Info]\n[Events]\nFormat: Layer, Start\n", "ass", "it holds no readable subtitle lines")]
    public void Content_must_be_a_readable_subtitle(string content, string extension, string? problem) =>
        Assert.Equal(problem, SubtitleFiles.Problem(Encoding.UTF8.GetBytes(content), extension));

    [Fact]
    public void Content_that_is_not_utf8_is_refused() =>
        Assert.Equal("its text is not valid UTF-8",
            SubtitleFiles.Problem([.. "1\n00:00:01,000 --> 00:00:02,000\n"u8, 0xE9, 0x0A], "srt"));

    [Fact]
    public void The_probe_reads_what_a_track_is_for_from_its_flags_or_its_title()
    {
        var probe = MediaProbeService.Parse("""
            {"streams":[
              {"codec_type":"subtitle","codec_name":"subrip","disposition":{"forced":1,"hearing_impaired":0}},
              {"codec_type":"subtitle","codec_name":"subrip","disposition":{"forced":0,"hearing_impaired":1}},
              {"codec_type":"subtitle","codec_name":"subrip","tags":{"title":"English SDH"}},
              {"codec_type":"subtitle","codec_name":"subrip","tags":{"TITLE":"English (Forced)"}},
              {"codec_type":"subtitle","codec_name":"subrip","tags":{"title":"Unforced accents"}},
              {"codec_type":"subtitle","codec_name":"subrip","disposition":{"comment":1}},
              {"codec_type":"subtitle","codec_name":"subrip","tags":{"title":"Director's Commentary"}}
            ],"format":{"format_name":"matroska,webm"}}
            """, ".mkv");

        Assert.Equal(["forced", "sdh", "sdh", "forced", null, "commentary", "commentary"], probe.SubtitleRoles);
    }

    [Fact]
    public void Track_cleanup_takes_a_file_whose_only_work_is_moving_subtitles_to_files()
    {
        var decision = CandidateEvaluator.Evaluate(Film(["eng", "fra"], ["subrip", "hdmv_pgs_subtitle"]), Cleanup);

        Assert.True(decision.IsEligible);
        Assert.Equal("Move 1 subtitle track(s) (eng) to files", decision.Reason);
        Assert.True(CandidateEvaluator.Evaluate(Film(["eng", "fra"], ["subrip", "ass"]),
            Cleanup with { KeepSubtitleLanguages = ["eng"], SaveSubtitleLanguages = ["eng"] }) is
            { IsEligible: true, Reason: "Remove 1 subtitle track(s) (fra) not in the kept languages; Move 1 subtitle track(s) (eng) to files" });
    }

    [Fact]
    public void Track_cleanup_skips_a_file_it_would_leave_unchanged_and_asks_for_a_probe_when_formats_are_unknown()
    {
        Assert.Contains("no text subtitles", CandidateEvaluator.Evaluate(Film(["eng"], ["hdmv_pgs_subtitle"]), Cleanup).Reason);
        Assert.Contains("re-probe", CandidateEvaluator.Evaluate(Film(["eng"], null), Cleanup).Reason);
        Assert.False(CandidateEvaluator.Evaluate(Film(["eng"], ["subrip"]), Cleanup with { RemoveSavedSubtitles = false }).IsEligible);
    }

    [Fact]
    public void An_already_efficient_file_in_an_encoding_library_is_not_re_encoded_for_its_subtitles() =>
        Assert.False(CandidateEvaluator.Evaluate(Film(["eng"], ["subrip"]) with { VideoCodec = "hevc" }, SaveAndRemove).IsEligible);

    [Fact]
    public void The_plan_says_which_tracks_become_files()
    {
        var plan = OptimisationPlanner.Plan(Film(["eng", "eng"], ["subrip", "hdmv_pgs_subtitle"]), Cleanup, crf: null);

        Assert.Equal([new PlannedTrack(0, "eng", false, true), new PlannedTrack(1, "eng", true)], plan.SubtitleTracks);
    }

    [Fact]
    public void The_track_cleanup_profile_keeps_the_subtitle_choices_and_a_new_attempt_forgets_the_old_plan()
    {
        var rules = RuleResolver.Resolve(RuleProfile.TrackCleanup,
            new RuleOverrides { SaveSubtitleFiles = true, RemoveSavedSubtitles = true, SaveSubtitleLanguages = ["eng"] });
        Assert.True(rules is { SaveSubtitleFiles: true, RemoveSavedSubtitles: true, SaveSubtitleLanguages: ["eng"] });

        var job = new Optimisarr.Data.Job { SubtitleFilePlanJson = "{}" };
        QueueDispatcher.PrepareForAttempt(job, DateTimeOffset.UtcNow);
        Assert.Null(job.SubtitleFilePlanJson);
    }
}
