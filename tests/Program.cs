using System.Reflection;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Coverarr;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;

static void Check(bool ok, string what) { if (!ok) throw new Exception(what); }
Check(new OverlayConfig().Enabled == false, "Default must be off");
Check(new OverlayConfig().MediaRoots.Length == 0, "Default must have no library folders");
Check(Guid.Parse(Plugin.PluginGuid) != Guid.Empty, "Plugin ID invalid");
Check(typeof(IHasWebPages).IsAssignableFrom(typeof(Plugin)), "Plugin settings page registration missing");
Check(typeof(IPluginServiceRegistrator).IsAssignableFrom(typeof(ServiceRegistrator)), "Service registration missing");
foreach(var type in new[]{typeof(Plugin),typeof(GridArtworkOverlayFilter),typeof(ItemDetailsOverlayFilter),typeof(PosterCache),typeof(ProviderLookup),typeof(PrimaryPosterFilter),typeof(ServiceRegistrator)})
    RuntimeHelpers.RunClassConstructor(type.TypeHandle);
using var resource=typeof(Plugin).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Coverarr.Configuration.index.html");
Check(resource is not null,"Settings page is missing from the DLL");
using var reader=new StreamReader(resource!);
Check(reader.ReadToEnd().Contains(Plugin.PluginGuid,StringComparison.Ordinal),"Settings page references another plugin ID");
var disk=Path.GetPathRoot(Path.GetFullPath("."))!;
var media=Path.Combine(disk,"media-tests","films");
var folder=Path.Combine(media,"Example Film");
var movie=Path.Combine(folder,"example.mkv");
var stream=Path.Combine(folder,"example.strm");
Check(OverlayRuntime.IsUnderAllowedRoot(movie,[media],false),"In-scope local movie skipped");
Check(!OverlayRuntime.IsUnderAllowedRoot(movie,[],false),"Empty folders should fail closed");
Check(!OverlayRuntime.IsUnderAllowedRoot(movie,[disk],false),"Whole filesystem root should be refused");
Check(!OverlayRuntime.IsUnderAllowedRoot(Path.Combine(disk,"media-tests","films-old","example.mkv"),[media],false),"Adjacent prefix escaped the allowlist");
Check(!OverlayRuntime.IsUnderAllowedRoot(Path.Combine(media,"..","private","example.mkv"),[media],false),"Sibling path escaped the allowlist");
Check(!OverlayRuntime.IsUnderAllowedRoot("https://example.invalid/example.mkv",[media],false),"Remote URI accepted");
Check(!OverlayRuntime.IsUnderAllowedRoot(stream,[media],false),"Stream pointers should require opt-in");
Check(OverlayRuntime.IsUnderAllowedRoot(stream,[media],true),"Opted-in local stream pointer skipped");
Console.WriteLine("Coverarr checks passed: plugin initializers, embedded configuration, and opt-in path boundaries.");
