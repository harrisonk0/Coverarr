using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Coverarr;

public sealed class OutboundThrottle
{
    private readonly SemaphoreSlim _gate = new(1,1);
    private long _last;
    public async Task Wait(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_last != 0 && TimeSpan.FromMilliseconds(1550) - Stopwatch.GetElapsedTime(_last) is var delay && delay > TimeSpan.Zero)
                await Task.Delay(delay, ct);
            _last = Stopwatch.GetTimestamp();
        }
        finally { _gate.Release(); }
    }
}

public sealed record OverlayImage(byte[] Bytes,string Mime);
public sealed class PosterCache(OutboundThrottle throttle, ProviderLookup provider) : IDisposable
{
    public static bool Enabled => OverlayRuntime.Enabled && OverlayRuntime.Artwork;
    private sealed record Claim(Guid Id, string? Path, string Tag, bool Episode, Lookup? Deferred, ImageType Type);
    private readonly object _sync = new();
    private readonly MemoryCache _byItem = new(new MemoryCacheOptions { SizeLimit = 768 });
    private readonly MemoryCache _byTag = new(new MemoryCacheOptions { SizeLimit = 768 });
    private readonly MemoryCache _jpeg = new(new MemoryCacheOptions { SizeLimit = 20 * 1024 * 1024 });
    private readonly SemaphoreSlim _images = new(1,1);
    private readonly SemaphoreSlim _cold = new(4,4);
    private readonly HttpClient _http = new(new HttpClientHandler { UseCookies=false, UseProxy=false, AllowAutoRedirect=false }) { Timeout=TimeSpan.FromSeconds(4) };
    private bool _paused;
    private long _retryDelayUntil;
    private static bool Allowed(Claim c) => Enabled && (!c.Episode || OverlayRuntime.EpisodeStills) &&
        (c.Type==ImageType.Primary || OverlayRuntime.ExtraMetadata) &&
        (c.Deferred is null || OverlayRuntime.GridArtwork);
    public string? Advertise(Guid item, string? path, bool episode, Lookup? deferred, ImageType type=ImageType.Primary)
    {
        if (path is null && deferred is null) return null;
        lock (_sync)
        {
            if (_byItem.TryGetValue((item,type),out Claim? old) && old is not null && old.Episode==episode && Allowed(old) &&
                (path is null || old.Path==path) && (old.Deferred is null || old.Deferred==deferred) && _byTag.TryGetValue(old.Tag,out _)) return old.Tag;
            var tag=Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
            var c=new Claim(item,path,tag,episode,deferred,type);
            var options=new MemoryCacheEntryOptions { Size=1, AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(4) };
            _byTag.Set(tag,c,options);
            if (!_byTag.TryGetValue(tag,out _)) return null;
            _byItem.Set((item,type),c,options); return tag;
        }
    }
    public async Task<OverlayImage?> Get(Guid item, string tag, ImageType type, CancellationToken ct)
    {
        if (tag.Length!=32 || !_byTag.TryGetValue(tag,out Claim? c) || c is null || c.Id!=item || c.Type!=type || !Allowed(c)) return null;
        var path=c.Path;
        var prefix=type switch {ImageType.Backdrop=>"/t/p/w780",ImageType.Logo=>"/t/p/w300",ImageType.Thumb=>"/t/p/w300",_=>c.Episode?"/t/p/w300":"/t/p/w342"};
        var mime=type==ImageType.Logo?"image/png":"image/jpeg";
        if (path is not null && _jpeg.TryGetValue(prefix+path,out OverlayImage? hot)) return hot;
        if (_paused || Stopwatch.GetTimestamp()<_retryDelayUntil || !await _cold.WaitAsync(0,ct)) return null;
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct); deadline.CancelAfter(TimeSpan.FromMilliseconds(7100));
            if (path is null && c.Deferred is Lookup q)
            {
                var m=await provider.GetAsync(q,deadline.Token,4500);
                path=type switch {ImageType.Backdrop or ImageType.Thumb=>m?.Backdrop,ImageType.Logo=>m?.Logo,_=>m?.Poster};
                if (path is not null)
                {
                    lock (_sync)
                    {
                        var updated=c with { Path=path };
                        var options=new MemoryCacheEntryOptions{Size=1,AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(4)};
                        _byTag.Set(tag,updated,options);
                        if (_byItem.TryGetValue((item,type),out Claim? top) && top?.Tag==tag) _byItem.Set((item,type),updated,options);
                    }
                }
            }
            if (path is null || !Allowed(c)) return null;
            var resource=prefix+path;
            if (_jpeg.TryGetValue(resource,out OverlayImage? existing)) return existing;
            await _images.WaitAsync(deadline.Token);
            try
            {
                if (_jpeg.TryGetValue(resource,out existing)) return existing;
                if (_paused || Stopwatch.GetTimestamp()<_retryDelayUntil) return null;
                await throttle.Wait(deadline.Token);
                if (!Allowed(c)) return null;
                using var r=await _http.GetAsync("https://image.tmdb.org"+resource,HttpCompletionOption.ResponseHeadersRead,deadline.Token);
                if (r.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized) { _paused=true; return null; }
                if (r.StatusCode!=HttpStatusCode.OK) { if (r.StatusCode!=HttpStatusCode.NotFound) _retryDelayUntil=Stopwatch.GetTimestamp()+Stopwatch.Frequency*45; return null; }
                if (r.Content.Headers.ContentType?.MediaType!=mime || r.Content.Headers.ContentLength is > 1048576) return null;
                using var stream=await r.Content.ReadAsStreamAsync(deadline.Token); using var data=new MemoryStream(); var block=new byte[8192];
                for(int n;(n=await stream.ReadAsync(block,deadline.Token))>0;)
                { if (data.Length+n>1048576) return null; data.Write(block,0,n); }
                var b=data.ToArray();
                if (b.Length<300 || (mime=="image/jpeg" ? b[0]!=0xff || b[1]!=0xd8 || b[^2]!=0xff || b[^1]!=0xd9 : !b.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}))) return null;
                var file=new OverlayImage(b,mime);
                _jpeg.Set(resource,file,new MemoryCacheEntryOptions{Size=b.Length,AbsoluteExpirationRelativeToNow=TimeSpan.FromHours(4)}); return file;
            }
            finally { _images.Release(); }
        }
        finally { _cold.Release(); }
    }
    public void Dispose() { _http.Dispose(); _byItem.Dispose(); _byTag.Dispose(); _jpeg.Dispose(); _images.Dispose(); _cold.Dispose(); }
}

public sealed class PrimaryPosterFilter(PosterCache posters) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        Guid id=Guid.Empty;
        string? tag=null; ImageType type=default;
        var eligible=PosterCache.Enabled && context.ActionDescriptor is ControllerActionDescriptor d && d.ControllerName=="Image" &&
            d.MethodInfo.Name is "GetItemImage" or "GetItemImageByIndex" &&
            (HttpMethods.IsGet(context.HttpContext.Request.Method) || HttpMethods.IsHead(context.HttpContext.Request.Method)) &&
            context.ActionArguments.TryGetValue("itemId",out var iv) && iv is Guid g && (id=g)!=Guid.Empty &&
            context.ActionArguments.TryGetValue("imageType",out var it) && it is ImageType i && (type=i) is ImageType.Primary or ImageType.Backdrop or ImageType.Logo or ImageType.Thumb &&
            (!context.ActionArguments.TryGetValue("imageIndex",out var ix) || ix is null or 0) &&
            context.ActionArguments.TryGetValue("tag",out var tg) && tg is string tx && (tag=tx).Length==32;
        var result=await next();
        if (!eligible || tag is null || result.Canceled || result.Exception is not null ||
            result.Result is not (StatusCodeResult {StatusCode:404} or ObjectResult {StatusCode:404})) return;
        try
        {
            var bytes=await posters.Get(id,tag,type,context.HttpContext.RequestAborted);
            if (bytes is not null && PosterCache.Enabled)
            {
                context.HttpContext.Response.Headers.CacheControl="private, max-age=900";
                result.Result=new FileContentResult(bytes.Bytes,bytes.Mime);
            }
        }
        catch (Exception) { /* Native 404 remains unchanged if the overlay cannot serve a validated image. */ }
    }
}
