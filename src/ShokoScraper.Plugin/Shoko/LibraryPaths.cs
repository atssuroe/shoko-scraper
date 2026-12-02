using System;
using ShokoScraper.Core.Layout;

namespace ShokoScraper.Plugin.Shoko;

/// <summary>Path comparison for the library on this machine.</summary>
public static class LibraryPaths
{
    /// <summary>Case-insensitive on Windows, case-sensitive elsewhere.</summary>
    public static PathRules Rules => OperatingSystem.IsWindows() ? PathRules.IgnoreCase : PathRules.Ordinal;
}
