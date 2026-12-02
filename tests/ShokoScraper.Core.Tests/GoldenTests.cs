using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;
using ShokoScraper.Core.Render;
using Xunit;

namespace ShokoScraper.Core.Tests;

/// <summary>
///   One folder per case under <c>Golden/</c>: <c>input.json</c> holds the <see cref="FileIdentity"/> records,
///   <c>expected/</c> the exact files (absolute paths without the leading separator), and <c>warnings.txt</c> the
///   warnings. Run with <c>UPDATE_GOLDEN=1</c> to rewrite the expected output after a deliberate change, then review
///   the diff.
/// </summary>
public class GoldenTests
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static TheoryData<string> Cases()
    {
        var data = new TheoryData<string>();
        foreach (var folder in Directory.GetDirectories(GoldenRoot()).Order(StringComparer.Ordinal))
            data.Add(Path.GetFileName(folder));
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Renders_exact_bytes(string caseName)
    {
        var caseFolder = Path.Combine(GoldenRoot(), caseName);
        var input = JsonSerializer.Deserialize<GoldenInput>(File.ReadAllBytes(Path.Combine(caseFolder, "input.json")), Json)
            ?? throw new InvalidOperationException("Empty input.json");

        var (actual, warnings) = RenderAll(input);
        var expectedFolder = Path.Combine(caseFolder, "expected");
        var warningsFile = Path.Combine(caseFolder, "warnings.txt");
        var warningsText = string.Concat(warnings.Select(warning => warning + "\n"));

        if (Environment.GetEnvironmentVariable("UPDATE_GOLDEN") == "1")
        {
            if (Directory.Exists(expectedFolder))
                Directory.Delete(expectedFolder, recursive: true);
            foreach (var (path, bytes) in actual)
            {
                var target = Path.Combine(expectedFolder, path.TrimStart('/'));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllBytes(target, bytes);
            }

            File.WriteAllText(warningsFile, warningsText, new UTF8Encoding(false));
            return;
        }

        var expected = Directory.Exists(expectedFolder)
            ? Directory.GetFiles(expectedFolder, "*", SearchOption.AllDirectories)
                .ToDictionary(file => "/" + Path.GetRelativePath(expectedFolder, file).Replace('\\', '/'), File.ReadAllBytes)
            : [];

        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        foreach (var (path, bytes) in expected)
            Assert.True(bytes.AsSpan().SequenceEqual(actual[path]), $"{path} differs.\n--- expected\n{Encoding.UTF8.GetString(bytes)}\n--- actual\n{Encoding.UTF8.GetString(actual[path])}");
        Assert.Equal(File.Exists(warningsFile) ? File.ReadAllText(warningsFile) : "", warningsText);
    }

    /// <summary>Renders every show in the case the way the worker will: each show sees the others' videos as foreign.</summary>
    internal static (Dictionary<string, byte[]> Files, List<string> Warnings) RenderAll(GoldenInput input)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var claimed = input.Files.Where(file => file.Kind is MediaKind.Episode or MediaKind.Movie).ToList();

        foreach (var showKey in input.Files.Select(file => file.ShowKey).Distinct().Order(StringComparer.Ordinal))
        {
            var foreign = claimed.Where(file => file.ShowKey != showKey).Select(file => file.VideoPath).Concat(input.OtherVideos).ToList();
            var result = ShowRenderer.Render(showKey, [.. input.Files.Where(file => file.ShowKey == showKey)], foreign, input.Options, PathRules.Ordinal);
            warnings.AddRange(result.Warnings);
            foreach (var (path, bytes) in result.Files)
                Assert.True(files.TryAdd(path, bytes), $"Two shows both render '{path}'.");
        }

        return (files, warnings);
    }

    private static string GoldenRoot([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "Golden");

    internal sealed record GoldenInput(IReadOnlyList<FileIdentity> Files)
    {
        public string? Description { get; init; }

        public RenderOptions Options { get; init; } = new();

        public IReadOnlyList<string> OtherVideos { get; init; } = [];
    }
}
