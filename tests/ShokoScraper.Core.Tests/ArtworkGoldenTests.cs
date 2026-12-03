using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShokoScraper.Core.Artwork;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using Xunit;

namespace ShokoScraper.Core.Tests;

/// <summary>
///   Planner golden tests (artwork bible section 12): one folder per case under <c>ArtworkGolden/</c>. <c>input.json</c>
///   holds the files (as in v1's golden cases), the candidate images per show key and the options; <c>expected.txt</c>
///   the exact artwork paths with their image IDs and hard-link targets, every slot decision, and the warnings. Run
///   with <c>UPDATE_GOLDEN=1</c> to rewrite after a deliberate change, then review the diff.
/// </summary>
public class ArtworkGoldenTests
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var folder in Directory.GetDirectories(Root()).Order(StringComparer.Ordinal))
            data.Add(Path.GetFileName(folder));
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Plans_exact_paths(string caseName)
    {
        var caseFolder = Path.Combine(Root(), caseName);
        var input = JsonSerializer.Deserialize<ArtInput>(File.ReadAllBytes(Path.Combine(caseFolder, "input.json")), Json)
            ?? throw new InvalidOperationException("Empty input.json");

        var actual = Describe(input);
        var expectedFile = Path.Combine(caseFolder, "expected.txt");
        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            File.WriteAllText(expectedFile, actual, new UTF8Encoding(false));
            return;
        }

        Assert.Equal(File.Exists(expectedFile) ? File.ReadAllText(expectedFile) : "", actual);
    }

    /// <summary>Plans every show of the case, each seeing the others' videos as foreign, and writes it all as text.</summary>
    internal static string Describe(ArtInput input)
    {
        var text = new StringBuilder();
        var claimed = input.Files.Where(file => file.Kind is MediaKind.Episode or MediaKind.Movie).ToList();
        var allPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var showKey in input.Files.Select(file => file.ShowKey).Distinct().Order(StringComparer.Ordinal))
        {
            var foreign = claimed.Where(file => file.ShowKey != showKey).Select(file => file.VideoPath).Concat(input.OtherVideos).ToList();
            var artwork = input.Artwork.TryGetValue(showKey, out var found) ? found : ShowArtwork.Empty;
            var result = ArtworkPlanner.Plan(showKey, [.. input.Files.Where(file => file.ShowKey == showKey)], foreign, artwork, input.Options.ToOptions(), PathRules.Ordinal, input.Numbering, input.PlexmatchFollowsAbsolute);

            text.Append("## ").Append(showKey).Append(result.IsDeferred ? " (deferred)" : "").Append('\n');
            foreach (var image in result.Images)
            {
                Assert.True(allPaths.Add(image.Path), $"Two shows both plan '{image.Path}'.");
                text.Append(image.Path).Append(" <- ").Append(image.ImageId);
                if (image.LinkTo is { } link)
                    text.Append(" (link to ").Append(link).Append(')');
                text.Append('\n');
            }

            foreach (var slot in result.Slots)
            {
                text.Append("- ").Append(slot.Subject).Append(" / ").Append(slot.Slot).Append(": ").Append(slot.Choice.State);
                if (slot.Choice.Image is { } image)
                    text.Append(' ').Append(image.ImageId);
                if (slot.Choice.Missing is { } missing)
                    text.Append(" (fetch ").Append(missing.ImageId).Append(')');
                text.Append(" | ").Append(slot.Choice.Reason).Append('\n');
            }

            foreach (var warning in result.Warnings)
                text.Append("! ").Append(warning).Append('\n');
        }

        return text.ToString();
    }

    private static string Root([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "ArtworkGolden");

    internal sealed record ArtInput(IReadOnlyList<FileIdentity> Files)
    {
        public string? Description { get; init; }

        public IReadOnlyList<string> OtherVideos { get; init; } = [];

        public ArtOptionsInput Options { get; init; } = new();

        public Dictionary<string, ShowArtwork> Artwork { get; init; } = [];

        public ShokoScraper.Core.Render.NumberingMode Numbering { get; init; }

        public bool PlexmatchFollowsAbsolute { get; init; } = true;
    }

    /// <summary>The options as JSON: anything left out keeps its default.</summary>
    internal sealed record ArtOptionsInput
    {
        public bool? Enabled { get; init; }
        public List<string>? Targets { get; init; }
        public PlexAgent? PlexAgent { get; init; }
        public List<ArtSlot>? Slots { get; init; }
        public ArtworkSourceMode? Source { get; init; }
        public bool? SourceFallback { get; init; }
        public bool? RespectPreferred { get; init; }
        public List<string>? Languages { get; init; }
        public bool? TextlessBackdrops { get; init; }
        public bool? DedupeWithHardlinks { get; init; }

        public ArtworkOptions ToOptions()
        {
            var defaults = new ArtworkOptions();
            return defaults with
            {
                Enabled = Enabled ?? defaults.Enabled,
                Targets = Targets is null ? defaults.Targets : Targets.Aggregate(ArtworkTargets.None, (all, name) => all | Enum.Parse<ArtworkTargets>(name)),
                PlexAgent = PlexAgent ?? defaults.PlexAgent,
                Slots = Slots is null ? defaults.Slots : new HashSet<ArtSlot>(Slots),
                Source = Source ?? defaults.Source,
                SourceFallback = SourceFallback ?? defaults.SourceFallback,
                RespectPreferred = RespectPreferred ?? defaults.RespectPreferred,
                Languages = Languages ?? defaults.Languages,
                TextlessBackdrops = TextlessBackdrops ?? defaults.TextlessBackdrops,
                DedupeWithHardlinks = DedupeWithHardlinks ?? defaults.DedupeWithHardlinks,
            };
        }
    }
}
