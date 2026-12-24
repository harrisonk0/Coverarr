using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Coverarr;

public sealed class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<OverlayRuntime>();
        services.AddSingleton<OutboundThrottle>();
        services.AddSingleton<ProviderLookup>();
        services.AddSingleton<PosterCache>();
        services.AddSingleton<PrimaryPosterFilter>();
        services.AddSingleton<ItemDetailsOverlayFilter>();
        services.AddSingleton<GridArtworkOverlayFilter>();
        services.PostConfigure<MvcOptions>(o => { o.Filters.AddService<ItemDetailsOverlayFilter>(); o.Filters.AddService<PrimaryPosterFilter>(); o.Filters.AddService<GridArtworkOverlayFilter>(); });
    }
}

public sealed class ItemDetailsOverlayFilter(ProviderLookup lookup, PosterCache posters) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        Guid id = Guid.Empty;
        var eligible = OverlayRuntime.Enabled &&
            HttpMethods.IsGet(context.HttpContext.Request.Method) &&
            context.ActionDescriptor is ControllerActionDescriptor d &&
            d.ControllerName == "UserLibrary" && d.MethodInfo.Name is "GetItem" or "GetItemLegacy" &&
            context.ActionArguments.TryGetValue("itemId", out var v) && v is Guid g && (id = g) != Guid.Empty;
        var result = await next();
        if (!eligible || result.Exception is not null || result.Canceled ||
            result.Result is not ObjectResult { Value: BaseItemDto dto } obj ||
            (obj.StatusCode is not null && obj.StatusCode != 200) || dto.Id != id ||
            result.HttpContext.RequestAborted.IsCancellationRequested ||
            string.IsNullOrWhiteSpace(dto.Name)) return;
        var k = dto.Type.ToString();
        if (k is not ("Episode" or "Movie" or "Series" or "Season") || (k=="Season" && !OverlayRuntime.SeasonArtwork)) return;
        var extras=k is "Movie" or "Series" && OverlayRuntime.ExtraMetadata;
        var wantPoster = PosterCache.Enabled &&
            (k == "Episode" ? OverlayRuntime.EpisodeStills : k=="Season" ? OverlayRuntime.SeasonArtwork :
                OverlayRuntime.Artwork) &&
            !(dto.ImageTags?.ContainsKey(ImageType.Primary) ?? false);
        var needRich=extras && (dto.Taglines is not { Length:>0 } || dto.Genres is not { Length:>0 } || !dto.CommunityRating.HasValue ||
            string.IsNullOrWhiteSpace(dto.OriginalTitle) || !(dto.ImageTags?.ContainsKey(ImageType.Logo)??false));
        if (!wantPoster && !needRich && (!extras || dto.BackdropImageTags is {Length:>0}) && !string.IsNullOrWhiteSpace(dto.Overview)) return;
        try
        {
            var data = await lookup.GetAsync(new(id, k, dto.Name, dto.ProductionYear, dto.SeriesId, dto.ParentIndexNumber, dto.IndexNumber, wantPoster, needRich), result.HttpContext.RequestAborted);
            if (data is not null && OverlayRuntime.Enabled)
            {
                if (data.Overview is not null && string.IsNullOrWhiteSpace(dto.Overview)) dto.Overview = data.Overview;
                if (extras && OverlayRuntime.ExtraMetadata)
                {
                    if (string.IsNullOrWhiteSpace(dto.OriginalTitle) && data.OriginalTitle is not null) dto.OriginalTitle=data.OriginalTitle;
                    if (!dto.CommunityRating.HasValue && data.Rating is float score) dto.CommunityRating=score;
                    if (dto.Taglines is not {Length:>0} && data.Tagline is string line) dto.Taglines=[line];
                    if (dto.Genres is not {Length:>0} && dto.GenreItems is not {Length:>0} && data.Genres is {Length:>0} genres) dto.Genres=genres;
                    if (PosterCache.Enabled && data.Backdrop is string bd)
                    {
                        if (dto.BackdropImageTags is not {Length:>0} && posters.Advertise(id,bd,false,null,ImageType.Backdrop) is string backdrop) dto.BackdropImageTags=[backdrop];
                        if (!(dto.ImageTags?.ContainsKey(ImageType.Thumb)??false) && posters.Advertise(id,bd,false,null,ImageType.Thumb) is string thumb)
                        { dto.ImageTags ??= new(); dto.ImageTags.TryAdd(ImageType.Thumb,thumb); }
                    }
                    if (PosterCache.Enabled && data.Logo is string lp && !(dto.ImageTags?.ContainsKey(ImageType.Logo)??false) && posters.Advertise(id,lp,false,null,ImageType.Logo) is string logo)
                    { dto.ImageTags ??= new(); dto.ImageTags.TryAdd(ImageType.Logo,logo); }
                }
                if (wantPoster && data.Poster is not null && PosterCache.Enabled)
                {
                    dto.ImageTags ??= new();
                    if (posters.Advertise(id, data.Poster, k=="Episode", null) is string tag) dto.ImageTags.TryAdd(ImageType.Primary, tag);
                }
            }
        }
        catch (Exception) { /* The original Jellyfin response is always the fallback. */ }
    }
}
