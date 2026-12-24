using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Jellyfin.Plugin.Coverarr;

public sealed class OverlayConfig : BasePluginConfiguration
{
    public bool Enabled { get; set; }
    public bool EnableArtwork { get; set; } = true;
    public bool EnableGridArtwork { get; set; } = true;
    public bool EnableEpisodeStills { get; set; } = true;
    public bool EnableSeasonArtwork { get; set; } = true;
    public bool EnableExtraMetadata { get; set; } = true;
    public bool IncludeStreamFiles { get; set; }
    public string[] MediaRoots { get; set; } = [];
}

public sealed class Plugin : BasePlugin<OverlayConfig>, IHasWebPages
{
    public const string DisplayName="Coverarr";
    public const string PluginGuid="3437bf61-5102-4107-8552-824d8d3bec7d";
    public static Plugin? Instance { get; private set; }
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths,xml) { Instance=this; }
    public override string Name => DisplayName;
    public override Guid Id => new(PluginGuid);
    public override string Description => "Read-only, on-demand metadata and artwork for existing library items.";
    public IEnumerable<PluginPageInfo> GetPages() =>
        [new() { Name="CoverarrConfiguration", EmbeddedResourcePath=$"{typeof(Plugin).Namespace}.Configuration.index.html" }];
}

public sealed class OverlayRuntime(IApplicationPaths paths)
{
    private static OverlayConfig? Config => Plugin.Instance?.Configuration;
    public static bool Enabled => Config is { Enabled:true, MediaRoots.Length:>0 };
    public static bool Artwork => Enabled && Config?.EnableArtwork==true;
    public static bool GridArtwork => Artwork && Config?.EnableGridArtwork==true;
    public static bool SeasonArtwork => Artwork && Config?.EnableSeasonArtwork==true;
    public static bool EpisodeStills => Artwork && Config?.EnableEpisodeStills==true;
    public static bool ExtraMetadata => Enabled && Config?.EnableExtraMetadata==true;
    public string DatabasePath => Path.Combine(paths.DataPath,"jellyfin.db");
    public string? TryTmdbKey()
    {
        var configured=Environment.GetEnvironmentVariable("COVERARR_TMDB_API_KEY");
        if (IsApiKey(configured)) return configured;
        if (!string.IsNullOrWhiteSpace(configured)) return null;
        try
        {
            var filename=Path.Combine(paths.PluginConfigurationsPath,"Jellyfin.Plugin.Tmdb.xml");
            if (!File.Exists(filename) || new FileInfo(filename).Length>65536) return null;
            var key=XDocument.Load(filename).Descendants().SingleOrDefault(x=>x.Name.LocalName=="TmdbApiKey")?.Value.Trim();
            return IsApiKey(key)?key:null;
        }
        catch (Exception) { return null; }
    }
    private static bool IsApiKey(string? s) => s is not null && Regex.IsMatch(s,"^[a-fA-F0-9]{32}$",RegexOptions.CultureInvariant);
    public bool AllowsPath(string path)
    {
        try { return IsUnderAllowedRoot(path,Config?.MediaRoots??[],Config?.IncludeStreamFiles==true); }
        catch (Exception) { return false; }
    }
    public static bool IsUnderAllowedRoot(string path, IEnumerable<string> roots, bool includeStreamFiles)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith("//",StringComparison.Ordinal) || path.StartsWith(@"\\",StringComparison.Ordinal)) return false;
        if (!includeStreamFiles && Path.GetExtension(path).Equals(".strm",StringComparison.OrdinalIgnoreCase)) return false;
        var p=Path.GetFullPath(path);
        foreach (var r in roots.Take(64))
        {
            if (string.IsNullOrWhiteSpace(r) || !Path.IsPathFullyQualified(r) || r.StartsWith("//",StringComparison.Ordinal) || r.StartsWith(@"\\",StringComparison.Ordinal) || string.Equals(Path.GetPathRoot(r),Path.GetFullPath(r),StringComparison.OrdinalIgnoreCase)) continue;
            var relative=Path.GetRelativePath(Path.GetFullPath(r),p);
            if (relative!=".." && !relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal) && !Path.IsPathFullyQualified(relative)) return true;
        }
        return false;
    }
}
