using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using ShokoScraper.Core.Layout;
using ShokoScraper.Core.Model;

namespace ShokoScraper.Core.Render;

/// <summary>How much an NFO file says (design bible section 7).</summary>
public enum NfoMode
{
    /// <summary>IDs, numbers, titles and year; the media server fetches the rest from TMDB.</summary>
    Identity,

    /// <summary>Also plots, air dates and special placement.</summary>
    Full,
}

/// <summary>Writes Kodi-spec NFO files: <c>tvshow.nfo</c>, <c>season.nfo</c>, episode and movie NFOs.</summary>
public static class NfoRenderer
{
    private const string Declaration = "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly XmlWriterSettings Settings = new()
    {
        Indent = true,
        IndentChars = "  ",
        NewLineChars = "\n",
        NewLineHandling = NewLineHandling.Replace,
        OmitXmlDeclaration = true,
        ConformanceLevel = ConformanceLevel.Fragment,
    };

    /// <summary>The NFO files for one show's episodes, keyed by path.</summary>
    public static IEnumerable<KeyValuePair<string, byte[]>> RenderShow(ShowPlan plan, RenderOptions options)
    {
        var seasonNames = options.SeasonNamesFromAnidb ? SeasonNames(plan.Folders.SelectMany(folder => folder.Files)) : new Dictionary<int, string>();
        var seasonEntries = SeasonEntries(plan.Folders.SelectMany(folder => folder.Files));
        foreach (var folder in plan.Folders)
        {
            if (folder.IsShowRoot)
                yield return new(Path.Combine(folder.Path, "tvshow.nfo"), TvShow(plan.Show, folder.CoveredFiles, seasonNames, options));

            if (folder.IsSeasonFolder && !folder.IsShared && folder.SingleSeason is { } season)
                yield return new(Path.Combine(folder.Path, "season.nfo"), Season(season, seasonEntries, seasonNames, options));

            foreach (var file in folder.Files)
                yield return new(Path.ChangeExtension(file.VideoPath, ".nfo"), Episode(file, options));
        }
    }

    /// <summary>The NFO files for one film: <c>movie.nfo</c> when it has its folder to itself, else one per video.</summary>
    public static IEnumerable<KeyValuePair<string, byte[]>> RenderMovie(MovieFolderPlan folder, RenderOptions options)
    {
        if (folder.IsAlone)
        {
            yield return new(Path.Combine(folder.Path, "movie.nfo"), Movie(folder.Files[0], options));
            yield break;
        }

        foreach (var file in folder.Files)
            yield return new(Path.ChangeExtension(file.VideoPath, ".nfo"), Movie(file, options));
    }

    /// <summary>
    ///   Names for regular seasons, from the AniDB entry behind them. A season is named only when exactly one entry
    ///   fills it and that entry fills no other regular season: a split cour (two entries, one season) or a
    ///   long-runner (one entry, many seasons) keeps TMDB's own season names. Specials are never named. A show whose
    ///   regular seasons come from a single AniDB entry gets no names at all: "Season 1" reads better than repeating the
    ///   show's AniDB title (found in the M3 audits).
    /// </summary>
    private static Dictionary<int, string> SeasonNames(IEnumerable<FileIdentity> files)
    {
        var pairs = files
            .SelectMany(file => file.Episodes.Where(episode => episode.Season > 0).Select(episode => (episode.Season, file.AnidbEntry)))
            .Distinct()
            .ToList();
        if (pairs.Select(pair => pair.AnidbEntry).Distinct().Count() < 2)
            return [];
        return pairs
            .GroupBy(pair => pair.Season)
            .Where(season => season.Select(pair => pair.AnidbEntry).Distinct().Count() == 1)
            .Select(season => (Season: season.Key, Entry: season.First().AnidbEntry))
            .Where(named => pairs.Where(pair => pair.AnidbEntry == named.Entry).Select(pair => pair.Season).Distinct().Count() == 1)
            .ToDictionary(named => named.Season, named => TextClean.Line(named.Entry.Title));
    }

    private static byte[] TvShow(ShowRef show, IReadOnlyList<FileIdentity> covered, Dictionary<int, string> seasonNames, RenderOptions options)
        => Document(xml =>
        {
            Open(xml, "tvshow");
            Element(xml, "title", TextClean.Line(show.Title));
            if (show.Year is { } year)
                Element(xml, "year", TextClean.Number(year));
            if (options.NfoMode == NfoMode.Full && show.Plot is { Length: > 0 } plot)
                Element(xml, "plot", TextClean.Block(plot));

            // The AniDB ID of the entry the show starts with: the earliest regular season, then specials.
            var first = covered
                .OrderBy(file => file.Episodes.Min(e => (e.Season == 0 ? int.MaxValue : e.Season, e.Episode)))
                .ThenBy(file => file.VideoPath, StringComparer.Ordinal)
                .First();
            UniqueIds(xml, ("tmdb", Id(show.TmdbShowId)), ("tvdb", Id(show.TvdbId)), ("imdb", show.ImdbId), ("anidb", Id(first.AnidbEntry.AnimeId)));

            var seasons = covered.SelectMany(file => file.Episodes).Select(episode => episode.Season).Distinct().Order();
            foreach (var season in seasons)
            {
                if (!seasonNames.TryGetValue(season, out var name))
                    continue;
                xml.WriteStartElement("namedseason");
                xml.WriteAttributeString("number", TextClean.Number(season));
                xml.WriteString(name);
                xml.WriteEndElement();
            }

            Close(xml, options);
        });

    /// <summary>
    ///   The seasons that are exactly one AniDB entry, across the whole show: one entry fills the season and that entry
    ///   fills no other season. Only such a season carries the entry's AniDB ID: a long-runner's TMDB seasons are
    ///   parts of one entry, and a split cour's entries are halves of one season, so neither is "the" entry.
    /// </summary>
    private static Dictionary<int, AnidbEntryRef> SeasonEntries(IEnumerable<FileIdentity> files)
    {
        var pairs = files.SelectMany(file => file.Episodes.Select(episode => (episode.Season, file.AnidbEntry))).Distinct().ToList();
        return pairs
            .GroupBy(pair => pair.Season)
            .Where(season => season.Select(pair => pair.AnidbEntry).Distinct().Count() == 1)
            .Select(season => (Season: season.Key, Entry: season.First().AnidbEntry))
            .Where(only => pairs.Where(pair => pair.AnidbEntry == only.Entry && (pair.Season > 0) == (only.Season > 0)).Select(pair => pair.Season).Distinct().Count() == 1)
            .ToDictionary(only => only.Season, only => only.Entry);
    }

    private static byte[] Season(int season, Dictionary<int, AnidbEntryRef> seasonEntries, Dictionary<int, string> seasonNames, RenderOptions options)
        => Document(xml =>
        {
            Open(xml, "season");
            Element(xml, "seasonnumber", TextClean.Number(season));
            if (seasonNames.TryGetValue(season, out var name))
                Element(xml, "title", name);
            if (seasonEntries.TryGetValue(season, out var entry))
                UniqueIds(xml, ("anidb", Id(entry.AnimeId)));

            Close(xml, options);
        });

    private static byte[] Episode(FileIdentity file, RenderOptions options)
        => Document([.. file.Episodes.Select<EpisodeRef, Action<XmlWriter>>(episode => xml =>
        {
            Open(xml, "episodedetails");
            if (episode.Title is { Length: > 0 } title)
                Element(xml, "title", TextClean.Line(title));
            Element(xml, "season", TextClean.Number(episode.Season));
            Element(xml, "episode", TextClean.Number(episode.Episode));
            if (options.NfoMode == NfoMode.Full)
            {
                if (episode.AirsBeforeSeason is { } beforeSeason)
                {
                    // Kodi reads display*, Jellyfin reads airsbefore_*; both mean the same here.
                    Element(xml, "displayseason", TextClean.Number(beforeSeason));
                    if (episode.AirsBeforeEpisode is { } beforeEpisode)
                        Element(xml, "displayepisode", TextClean.Number(beforeEpisode));
                    Element(xml, "airsbefore_season", TextClean.Number(beforeSeason));
                    if (episode.AirsBeforeEpisode is { } jellyfinBeforeEpisode)
                        Element(xml, "airsbefore_episode", TextClean.Number(jellyfinBeforeEpisode));
                }

                if (episode.Aired is { } aired)
                    Element(xml, "aired", aired.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (episode.Plot is { Length: > 0 } plot)
                    Element(xml, "plot", TextClean.Block(plot));
            }

            // AniDB numbering makes AniDB the default ID; the TMDB episode ID stays as a second one.
            if (options.Numbering == NumberingMode.Anidb)
                UniqueIds(xml, ("anidb", Id(episode.AnidbEpisodeId)), ("tmdb", Id(episode.TmdbEpisodeId)));
            else
                UniqueIds(xml, ("tmdb", Id(episode.TmdbEpisodeId)), ("anidb", Id(episode.AnidbEpisodeId)));
            Close(xml, options);
        })]);

    private static byte[] Movie(FileIdentity file, RenderOptions options)
        => Document(xml =>
        {
            Open(xml, "movie");
            Element(xml, "title", TextClean.Line(file.Show.Title));
            if (file.Show.Year is { } year)
                Element(xml, "year", TextClean.Number(year));
            if (options.NfoMode == NfoMode.Full && file.Show.Plot is { Length: > 0 } plot)
                Element(xml, "plot", TextClean.Block(plot));
            UniqueIds(xml, ("tmdb", Id(file.TmdbMovieId)), ("imdb", file.Show.ImdbId), ("anidb", Id(file.AnidbEntry.AnimeId)));
            Close(xml, options);
        });

    /// <summary>
    ///   Writes <c>uniqueid</c> elements for the IDs that are known, in the order given. The first known ID is the
    ///   default, so callers list TMDB first and AniDB last.
    /// </summary>
    private static void UniqueIds(XmlWriter xml, params (string Type, string? Value)[] ids)
    {
        var isFirst = true;
        foreach (var (type, value) in ids)
        {
            if (string.IsNullOrWhiteSpace(value))
                continue;
            xml.WriteStartElement("uniqueid");
            xml.WriteAttributeString("type", type);
            if (isFirst)
                xml.WriteAttributeString("default", "true");
            xml.WriteString(TextClean.Line(value));
            xml.WriteEndElement();
            isFirst = false;
        }
    }

    private static string? Id(int? value) => value is { } id ? TextClean.Number(id) : null;

    private static void Open(XmlWriter xml, string root)
    {
        xml.WriteStartElement(root);
        xml.WriteComment($" {SidecarMarker.Text} {SidecarMarker.Version} ");
    }

    private static void Close(XmlWriter xml, RenderOptions options)
    {
        if (options.LockData)
            Element(xml, "lockdata", "true");
        xml.WriteEndElement();
    }

    private static void Element(XmlWriter xml, string name, string value) => xml.WriteElementString(name, value);

    private static byte[] Document(params Action<XmlWriter>[] roots)
    {
        var text = new StringBuilder(Declaration);
        foreach (var root in roots)
        {
            using var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            using (var xml = XmlWriter.Create(writer, Settings))
                root(xml);
            text.Append(writer.ToString()).Append('\n');
        }

        return Utf8.GetBytes(text.ToString());
    }
}
