using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Optimisarr.Core.Library;
using Optimisarr.Core.Rules;

namespace Optimisarr.Core.Queue;

/// <summary>
/// One text subtitle track to save as a file beside the video. <see cref="Suffix"/> follows the
/// video's own name, such as ".en.forced", and <see cref="Extension"/> is "srt" or "ass".
/// </summary>
public sealed record SubtitleFile(int TrackIndex, string Suffix, string Extension, bool ConvertToSrt);

/// <summary>
/// The subtitle files a job owes, frozen with its encode. <see cref="OffsetSeconds"/> is the shift
/// the encode gave every track, so a file stays in step with the video it is saved beside.
/// </summary>
public sealed record SubtitleFilePlan(IReadOnlyList<SubtitleFile> Files, double OffsetSeconds);

/// <summary>
/// Decides which subtitle tracks are saved as files, what they are called, and whether what FFmpeg
/// wrote is a subtitle. Only the text formats listed here can be saved, so an image-based or
/// unfamiliar track is never extracted and never removed by this rule.
/// </summary>
public static partial class SubtitleFiles
{
    public const string Forced = "forced";
    public const string HearingImpaired = "sdh";
    public const string Commentary = "commentary";

    private static bool IsAss(string? codec) => codec?.ToLowerInvariant() is "ass" or "ssa";

    private static bool IsText(string? codec) =>
        IsAss(codec) || codec?.ToLowerInvariant() is "subrip" or "mov_text" or "webvtt";

    /// <summary>
    /// The subtitle-relative indexes saved as files. Nothing is saved when the codecs are unknown or
    /// do not line up with the languages: a guess could remove a track that was never extracted.
    /// </summary>
    public static IReadOnlyList<int> SavedTracks(
        IReadOnlyList<string?>? languages, IReadOnlyList<string?>? codecs, RuleSettings rules)
    {
        if (!rules.SaveSubtitleFiles || languages is null || codecs is null || languages.Count != codecs.Count)
        {
            return [];
        }

        return Enumerable.Range(0, codecs.Count)
            .Where(index => IsText(codecs[index])
                && (rules.SaveSubtitleLanguages.Count == 0
                    || TrackLanguages.TryCanonicaliseKnown(languages[index], out var language)
                        && rules.SaveSubtitleLanguages.Contains(language, StringComparer.OrdinalIgnoreCase)))
            .ToArray();
    }

    /// <summary>Every subtitle track the new video leaves out: by the kept languages, or because it is saved as a file.</summary>
    public static IReadOnlyList<int> Removals(
        IReadOnlyList<string?>? languages, IReadOnlyList<string?>? codecs, RuleSettings rules)
    {
        if (languages is null)
        {
            return [];
        }

        var unwanted = SubtitleTrackSelection.SelectRemovals(languages, rules.KeepSubtitleLanguages);
        return rules.RemoveSavedSubtitles
            ? unwanted.Union(SavedTracks(languages, codecs, rules)).Order().ToArray()
            : unwanted;
    }

    /// <param name="roles">Per track, <see cref="Forced"/>, <see cref="Commentary"/>, <see cref="HearingImpaired"/> or null.</param>
    public static IReadOnlyList<SubtitleFile> Plan(
        IReadOnlyList<string?>? languages, IReadOnlyList<string?>? codecs, IReadOnlyList<string?>? roles, RuleSettings rules) =>
        SavedTracks(languages, codecs, rules)
            .Select(index =>
            {
                // Two-letter codes are what Bazarr writes and Jellyfin reads; an unknown language is left out.
                var language = TrackLanguages.FileNameCode(languages![index]) is { } code ? $".{code}" : "";
                var role = roles is not null && index < roles.Count && roles[index] is { } known ? $".{known}" : "";
                var ass = IsAss(codecs![index]);
                return new SubtitleFile(index, language + role, ass ? "ass" : "srt",
                    ConvertToSrt: !ass && !string.Equals(codecs[index], "subrip", StringComparison.OrdinalIgnoreCase));
            })
            .ToArray();

    /// <summary>
    /// Reads the source once and writes every planned track to its own output. A track already in
    /// its file's format is copied, so its text and styling are not rewritten.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string sourcePath, SubtitleFilePlan plan, IReadOnlyList<string> outputs)
    {
        // -n: an output that already exists is an error, never an overwrite.
        var arguments = new List<string> { "-hide_banner", "-nostdin", "-nostats", "-v", "error", "-xerror", "-n" };
        if (plan.OffsetSeconds != 0)
        {
            arguments.AddRange(["-itsoffset", plan.OffsetSeconds.ToString("0.#########", CultureInfo.InvariantCulture)]);
        }

        arguments.AddRange([.. MediaProbeService.InputRestrictions(sourcePath), "-i", sourcePath]);
        for (var index = 0; index < plan.Files.Count; index++)
        {
            var file = plan.Files[index];
            arguments.AddRange(["-map", $"0:s:{file.TrackIndex}", "-c:s", file.ConvertToSrt ? "subrip" : "copy", "-f", file.Extension, outputs[index]]);
        }

        return arguments;
    }

    /// <summary>The name for a video's subtitle file; <paramref name="number"/> above 1 tells apart names already taken.</summary>
    public static string PathFor(string videoPath, SubtitleFile file, int number) =>
        Path.Combine(
            Path.GetDirectoryName(videoPath) ?? string.Empty,
            $"{Path.GetFileNameWithoutExtension(videoPath)}{file.Suffix}{(number > 1 ? $".{number}" : "")}.{file.Extension}");

    /// <summary>Why this content is not a usable subtitle file, or null when it is.</summary>
    public static string? Problem(byte[] content, string extension)
    {
        if (content.Length == 0)
        {
            return "it is empty";
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return "its text is not valid UTF-8";
        }

        return (extension == "ass" ? AssLine() : SrtCue()).IsMatch(text) ? null : "it holds no readable subtitle lines";
    }

    [GeneratedRegex(@"^\d+:\d{2}:\d{2},\d{3} --> \d+:\d{2}:\d{2},\d{3}", RegexOptions.Multiline)]
    private static partial Regex SrtCue();

    [GeneratedRegex(@"^Dialogue:.*\d+:\d{2}:\d{2}\.\d{2},\d+:\d{2}:\d{2}\.\d{2},", RegexOptions.Multiline)]
    private static partial Regex AssLine();
}
