using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Coverarr;

public sealed record Lookup(Guid Id, string Kind, string Name, int? Year, Guid? Series, int? Season, int? Episode, bool WantPoster, bool WantExtras=false);
public sealed record Metadata(string? Overview, string? Poster, string? Backdrop=null, string? Logo=null, string? OriginalTitle=null, string? Tagline=null, string[]? Genres=null, float? Rating=null);
public sealed class ProviderLookup : IDisposable
{
    private readonly OverlayRuntime _runtime;
    private readonly Channel<(Lookup, TaskCompletionSource<Metadata?>)> _queue = Channel.CreateBounded<(Lookup, TaskCompletionSource<Metadata?>)>(new BoundedChannelOptions(12) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly MemoryCache _items = new(new MemoryCacheOptions { SizeLimit = 1024 });
    private readonly MemoryCache _source = new(new MemoryCacheOptions { SizeLimit = 48 });
    private readonly ConcurrentDictionary<Lookup, TaskCompletionSource<Metadata?>> _pending = new();
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate }) { Timeout = TimeSpan.FromSeconds(4) };
    private readonly CancellationToken _stopping;
    private readonly ILogger<ProviderLookup> _log;
    private readonly SemaphoreSlim _admissions = new(12, 12);
    private readonly OutboundThrottle _throttle;
    private bool _providerPaused;
    private DateTimeOffset _cooldown;
    private readonly Task _runner;
    public ProviderLookup(IHostApplicationLifetime life, ILogger<ProviderLookup> log, OutboundThrottle throttle, OverlayRuntime runtime)
    {
        _stopping = life.ApplicationStopping;
        _log = log;
        _throttle = throttle;
        _runtime = runtime;
        _runner = Task.Run(Run);
        log.LogInformation("Coverarr: read-only detail overlay initialized");
    }
    public async Task<Metadata?> GetAsync(Lookup q, CancellationToken cancel, int waitMs = 2300)
    {
        if (_items.TryGetValue(q, out Metadata? text)) return text;
        if (!_pending.TryGetValue(q, out var t))
        {
            if (!_admissions.Wait(0)) return null;
            var candidate = new TaskCompletionSource<Metadata?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_pending.TryAdd(q, candidate))
            {
                if (!_queue.Writer.TryWrite((q, candidate)))
                {
                    _pending.TryRemove(q, out _); _admissions.Release(); candidate.TrySetResult(null);
                }
                t = candidate;
            }
            else
            {
                _admissions.Release();
                if (!_pending.TryGetValue(q, out t)) return null;
            }
        }
        try { return await t.Task.WaitAsync(TimeSpan.FromMilliseconds(waitMs), cancel); }
        catch (TimeoutException) { return null; }
    }
    private async Task Run()
    {
        try
        {
            await foreach (var (q, t) in _queue.Reader.ReadAllAsync(_stopping))
            {
                Metadata? result = null;
                var ttl = TimeSpan.FromMinutes(10);
                try
                {
                    if (OverlayRuntime.Enabled) result = await Resolve(q);
                    if (result is not null) ttl = TimeSpan.FromHours(12);
                }
                catch (Exception e) when (e is not OperationCanceledException || !_stopping.IsCancellationRequested)
                { ttl = TimeSpan.FromSeconds(20); _log.LogDebug("Coverarr lookup skipped ({Kind})", e.GetType().Name); }
                finally
                {
                    if (!_stopping.IsCancellationRequested) _items.Set(q, result, new MemoryCacheEntryOptions { Size = 1, AbsoluteExpirationRelativeToNow = ttl });
                    t.TrySetResult(result); _pending.TryRemove(q, out _); _admissions.Release();
                }
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }
    private sealed record Local(string Id, string Type, string Name, int? Year, string? Series, int? Season, int? Episode, string? Overview, bool Locked);
    private static string Norm(string? value) => Regex.Replace((value ?? "").Trim(), @"\s+", " ").ToUpperInvariant();
    private static SqliteConnection Open(string filename)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = filename, Mode = SqliteOpenMode.ReadOnly, Pooling = true, DefaultTimeout = 1 }.ToString());
        c.Open(); return c;
    }
    private Local? Row(SqliteConnection c, Guid id)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id,Type,Name,ProductionYear,SeriesId,ParentIndexNumber,IndexNumber,Overview,IsLocked,Path,Data FROM BaseItems WHERE Id=$id AND coalesce(IsVirtualItem,0)=0";
        cmd.Parameters.AddWithValue("$id", id.ToString("D").ToUpperInvariant());
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.IsDBNull(9) || !_runtime.AllowsPath(r.GetString(9))) return null;
        return new(r.GetString(0),r.GetString(1).Split('.').Last(),r.GetString(2),r.IsDBNull(3)?null:r.GetInt32(3),r.IsDBNull(4)?null:r.GetString(4),r.IsDBNull(5)?null:r.GetInt32(5),r.IsDBNull(6)?null:r.GetInt32(6),r.IsDBNull(7)?null:r.GetString(7),(!r.IsDBNull(8)&&r.GetBoolean(8)) || (!r.IsDBNull(10)&&HasLockedFields(r.GetString(10))));
    }
    public List<Lookup> GridCandidates(IEnumerable<Lookup> candidates)
    {
        var eligible = new List<Lookup>();
        using var c=Open(_runtime.DatabasePath);
        using (var limit=c.CreateCommand()) { limit.CommandText="PRAGMA busy_timeout=0"; limit.ExecuteNonQuery(); }
        foreach (var q in candidates.Take(32))
        {
            var row=Row(c,q.Id);
            if (row is null || row.Type!=q.Kind || row.Name!=q.Name || row.Locked) continue;
            if (q.Kind=="Episode")
            {
                if (!Guid.TryParse(row.Series,out var parent) || parent!=q.Series || row.Season!=q.Season || row.Episode!=q.Episode ||
                    row.Season is not (>=0 and <=500) || row.Episode is not (>=1 and <=10000)) continue;
                var series=Row(c,parent);
                if (series is null || series.Locked || series.Type!="Series" || series.Year is not (>=1888 and <=2100)) continue;
            }
            else if (q.Kind=="Season")
            {
                if (!Guid.TryParse(row.Series,out var parent) || parent!=q.Series || row.Episode!=q.Episode || row.Episode is not (>=0 and <=500)) continue;
                var series=Row(c,parent);
                if (series is null || series.Locked || series.Type!="Series" || series.Year is not (>=1888 and <=2100)) continue;
            }
            else if (row.Year!=q.Year || row.Year is not (>=1888 and <=2100)) continue;
            eligible.Add(q);
        }
        return eligible;
    }
    private static int? ProviderId(SqliteConnection c, Local l)
    {
        using var q = c.CreateCommand();
        q.CommandText = "SELECT ProviderValue FROM BaseItemProviders WHERE ItemId=$id AND lower(ProviderId)='tmdb' LIMIT 2";
        q.Parameters.AddWithValue("$id", l.Id); using var r = q.ExecuteReader();
        if (!r.Read()) return null;
        if (!int.TryParse(r.GetString(0), out var n) || n <= 0 || r.Read()) throw new InvalidDataException();
        return n;
    }
    private static int? Num(JsonElement o, string k) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k,out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    private static string? Text(JsonElement o, string k) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k,out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static IEnumerable<JsonElement> Array(JsonElement o, string k) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k,out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];
    private static string? ImagePath(JsonElement x,string key) => Text(x,key) is string path && Regex.IsMatch(path,@"^/[A-Za-z0-9_-]{8,80}\.jpg$",RegexOptions.CultureInvariant) ? path : null;
    private static string? LogoPath(JsonElement x,string key) => Text(x,key) is string path && Regex.IsMatch(path,@"^/[A-Za-z0-9_-]{8,80}\.png$",RegexOptions.CultureInvariant) ? path : null;
    private static string? Clean(string? x,int max) => x?.Trim() is { Length: >=1 } s && s.Length<=max && !s.Contains('<') && !s.Contains('>') ? s : null;
    private static string? Overview(JsonElement x) => Text(x,"overview")?.Trim() is { Length: >=12 and <=8000 } s && !s.Contains('<') && !s.Contains('>') ? s : null;
    private static bool HasLockedFields(string data)
    {
        if (string.IsNullOrWhiteSpace(data)) return false;
        if (data.Length>262144) return true;
        try
        {
            using var j=JsonDocument.Parse(data);
            return j.RootElement.ValueKind!=JsonValueKind.Object || j.RootElement.EnumerateObject().Any(p=>
                (p.Name.Equals("LockedFields",StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind==JsonValueKind.Array && p.Value.GetArrayLength()>0) ||
                (p.Name.Equals("LockData",StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind==JsonValueKind.True));
        }
        catch (JsonException) { return true; }
    }
    private async Task<Metadata?> Resolve(Lookup q)
    {
        Local match; int? expected; int? epProvider = null;
        using (var c = Open(_runtime.DatabasePath))
        {
            var row = Row(c,q.Id);
            if (row is null || row.Type != q.Kind || row.Name != q.Name || row.Locked || (!q.WantPoster && !q.WantExtras && !string.IsNullOrWhiteSpace(row.Overview))) return null;
            match = row;
            if (row.Type == "Episode")
            {
                if (!Guid.TryParse(row.Series,out var parent) || parent != q.Series || row.Episode is not (>=1 and <=10000) || row.Season is not (>=0 and <=500) || row.Season != q.Season || row.Episode != q.Episode) return null;
                var series = Row(c,parent);
                if (series is null || series.Type != "Series" || series.Locked) return null;
                match = series; epProvider = ProviderId(c,row);
                using var d = c.CreateCommand(); d.CommandText = "SELECT count(*) FROM BaseItems WHERE SeriesId=$series AND ParentIndexNumber=$season AND IndexNumber=$ep AND Type LIKE '%.Episode'";
                d.Parameters.AddWithValue("$series",series.Id); d.Parameters.AddWithValue("$season",row.Season.Value); d.Parameters.AddWithValue("$ep",row.Episode.Value);
                if (Convert.ToInt32(d.ExecuteScalar(),CultureInfo.InvariantCulture)!=1) return null;
            }
            else if (row.Type == "Season")
            {
                if (!Guid.TryParse(row.Series,out var parent) || parent!=q.Series || row.Episode!=q.Episode || row.Episode is not (>=0 and <=500)) return null;
                var series=Row(c,parent);
                if (series is null || series.Type!="Series" || series.Locked) return null;
                match=series; epProvider=ProviderId(c,row);
                using var d=c.CreateCommand(); d.CommandText="SELECT count(*) FROM BaseItems WHERE SeriesId=$series AND IndexNumber=$season AND Type LIKE '%.Season'";
                d.Parameters.AddWithValue("$series",series.Id); d.Parameters.AddWithValue("$season",row.Episode.Value);
                if (Convert.ToInt32(d.ExecuteScalar(),CultureInfo.InvariantCulture)!=1) return null;
            }
            else if (row.Year != q.Year) return null;
            expected = ProviderId(c,match);
        }
        if (match.Name.Length is <1 or >250 || match.Year is not (>=1888 and <=2100)) return null;
        var movie = match.Type=="Movie"; var term=movie?"movie":"tv"; var year=match.Year.Value.ToString(CultureInfo.InvariantCulture);
        bool TitleMatches(string? remote) => remote is not null && Norm(remote)==Norm(match.Name);
        var search = await Fetch("lookup:"+match.Type+":"+Guid.Parse(match.Id).ToString("N"),"/3/search/"+term,
            [("query",match.Name),(movie?"year":"first_air_date_year",year),("include_adult","false")]);
        if (search is not JsonElement s || Num(s,"total_pages") != 1) return null;
        var hit = Array(s,"results").Where(x => TitleMatches(Text(x,movie?"title":"name")) && (Text(x,movie?"release_date":"first_air_date")?.StartsWith(year+"-",StringComparison.Ordinal)??false)).Take(2).ToArray();
        if (hit.Length!=1 || Num(hit[0],"id") is not int mid || mid<=0 || (expected.HasValue && expected.Value!=mid)) return null;
        if (q.Kind is "Movie" or "Series")
        {
            var poster=q.WantPoster ? ImagePath(hit[0],"poster_path") : null;
            var overview=Overview(hit[0]);
            var backdrop=ImagePath(hit[0],"backdrop_path");
            var oTitle=Clean(Text(hit[0],movie?"original_title":"original_name"),250);
            string? logo=null; string? tagline=null; string[]? genres=null; float? rate=null;
            if (q.WantExtras)
            {
                if (Num(hit[0],"vote_count") is >=5 && hit[0].TryGetProperty("vote_average",out var vr) && vr.ValueKind==JsonValueKind.Number && vr.TryGetSingle(out float f) && f is >0 and <=10)
                    rate=f;
                try
                {
                    var doc=await Fetch($"overlay-extra-v1:{term}:{mid}",$"/3/{term}/{mid}",[("append_to_response","images"),("include_image_language","en,null")]);
                    if (doc is JsonElement ext && Num(ext,"id")==mid && TitleMatches(Text(ext,movie?"title":"name")) &&
                        (Text(ext,movie?"release_date":"first_air_date")?.StartsWith(year+"-",StringComparison.Ordinal)??false))
                    {
                        tagline=Clean(Text(ext,"tagline"),320);
                        genres=Array(ext,"genres").Select(x=>Clean(Text(x,"name"),80)).Where(x=>x is not null).Select(x=>x!).Distinct(StringComparer.Ordinal).Take(16).ToArray();
                        if (ext.TryGetProperty("images",out var imgs))
                            logo=Array(imgs,"logos").Where(x=>Text(x,"iso_639_1") is "en" or null && Num(x,"width") is >=100).OrderByDescending(x=>Text(x,"iso_639_1")=="en").ThenByDescending(x=>Num(x,"vote_count")??0).Select(x=>LogoPath(x,"file_path")).FirstOrDefault(x=>x is not null);
                    }
                }
                catch (Exception) when (!_stopping.IsCancellationRequested) { /* Validated search metadata still safe. */ }
            }
            return new(overview,poster,backdrop,logo,oTitle,tagline,genres,rate);
        }
        var snum=q.Kind=="Season"?q.Episode:q.Season;
        var season = await Fetch($"tmdb-season:{mid}:{snum}",$"/3/tv/{mid}/season/{snum}",[]);
        if (season is not JsonElement a || Num(a,"season_number")!=snum) return null;
        if (q.Kind=="Season")
        {
            if (epProvider.HasValue && Num(a,"id")!=epProvider) return null;
            if (Norm(q.Name)!=Norm(Text(a,"name")) && Norm(q.Name)!=Norm($"Season {snum}") && !(snum==0 && Norm(q.Name)=="SPECIALS")) return null;
            var remote=Array(a,"episodes").Take(501).ToArray();
            if (remote.Length==0 || remote.Any(x=>Num(x,"show_id")!=mid || Num(x,"season_number")!=snum)) return null;
            return new(Overview(a),q.WantPoster?ImagePath(a,"poster_path"):null);
        }
        var eps=Array(a,"episodes").Where(x=>Num(x,"show_id")==mid && Num(x,"season_number")==q.Season && Num(x,"episode_number")==q.Episode).Take(2).ToArray();
        if (eps.Length!=1 || (epProvider.HasValue && Num(eps[0],"id")!=epProvider)) return null;
        var name=Norm(q.Name); var sn=q.Season!.Value; var en=q.Episode!.Value;
        var generic = new[]{match.Name,$"Episode {en}",$"Episode {en:00}",$"S{sn:00}E{en:00}",$"{match.Name} - S{sn:00}E{en:00}",$"{match.Name} S{sn:00}E{en:00}"}.Any(x=>Norm(x)==name);
        if (!generic && name!=Norm(Text(eps[0],"name"))) return null;
        var desc=Overview(eps[0]); var still=q.WantPoster?ImagePath(eps[0],"still_path"):null;
        return desc is not null || still is not null ? new(desc,still) : null;
    }
    private async Task<JsonElement?> Fetch(string cacheKey, string path, (string, string)[] query)
    {
        if (_source.TryGetValue(cacheKey,out JsonElement cached)) return cached;
        if (_providerPaused || DateTimeOffset.UtcNow < _cooldown) throw new InvalidOperationException();
        var key = _runtime.TryTmdbKey();
        if (key is null) return null;
        await _throttle.Wait(_stopping);
        if (!OverlayRuntime.Enabled) return null;
        var args=query.Append(("language","en-US")).Append(("api_key",key));
        var uri=new Uri("https://api.themoviedb.org"+path+"?"+string.Join("&",args.Select(x=>x.Item1+"="+Uri.EscapeDataString(x.Item2))));
        using var response=await _http.GetAsync(uri,HttpCompletionOption.ResponseHeadersRead,_stopping);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized)
        { _providerPaused=true; _log.LogWarning("Coverarr stopped outbound lookups (provider HTTP {Code})",(int)response.StatusCode); throw new HttpRequestException(); }
        if (response.StatusCode==HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) { _cooldown=DateTimeOffset.UtcNow.AddMinutes(2); throw new HttpRequestException(); }
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(_stopping); deadline.CancelAfter(TimeSpan.FromSeconds(4));
        await using var stream=await response.Content.ReadAsStreamAsync(deadline.Token);
        using var buf=new MemoryStream(); var block=new byte[8192];
        for (int n;(n=await stream.ReadAsync(block,deadline.Token))>0;)
        { if (buf.Length+n>2097152) throw new InvalidDataException(); buf.Write(block,0,n); }
        buf.Position=0; using var doc=await JsonDocument.ParseAsync(buf,cancellationToken:deadline.Token); var data=doc.RootElement.Clone();
        _source.Set(cacheKey,data,new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(12)});
        return data;
    }
    public void Dispose() { _queue.Writer.TryComplete(); if (_runner.IsCompleted) { _http.Dispose(); _items.Dispose(); _source.Dispose(); _admissions.Dispose(); } }
}
