using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Coverarr;

public sealed class GridArtworkOverlayFilter(PosterCache posters, ProviderLookup lookup) : IAsyncActionFilter
{
    private static bool Covered(ControllerActionDescriptor d) => (d.ControllerName,d.MethodInfo.Name) switch
    {
        ("Items","GetItems" or "GetItemsByUserIdLegacy" or "GetResumeItems" or "GetResumeItemsLegacy") => true,
        ("UserLibrary","GetLatestMedia" or "GetLatestMediaLegacy") => true,
        ("TvShows","GetNextUp" or "GetUpcomingEpisodes" or "GetEpisodes" or "GetSeasons") => true,
        ("Library","GetSimilarItems") => true,
        _ => false
    };
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var eligible=PosterCache.Enabled && OverlayRuntime.GridArtwork && HttpMethods.IsGet(context.HttpContext.Request.Method) &&
            context.ActionDescriptor is ControllerActionDescriptor d && Covered(d);
        var result=await next();
        if (!eligible || result.Canceled || result.Exception is not null || result.HttpContext.RequestAborted.IsCancellationRequested ||
            result.Result is not ObjectResult obj || (obj.StatusCode is not null && obj.StatusCode!=200)) return;
        var rows=obj.Value switch
        {
            QueryResult<BaseItemDto> q=>q.Items,
            IReadOnlyList<BaseItemDto> l=>l,
            _=>null
        };
        if (rows is null) return;
        try
        {
            var candidates=new Dictionary<Guid,(BaseItemDto Dto,Lookup Lookup)>();
            foreach(var row in rows.Take(48))
            {
                if (row is null || row.Id==Guid.Empty || string.IsNullOrWhiteSpace(row.Name) || !OverlayRuntime.GridArtwork) continue;
                var kind=row.Type.ToString();
                if (kind is not ("Movie" or "Series" or "Episode" or "Season") || (kind=="Episode" && !OverlayRuntime.EpisodeStills) || (kind=="Season" && !OverlayRuntime.SeasonArtwork)) continue;
                if ((row.ImageTags?.ContainsKey(ImageType.Primary)??false) && (!(kind is "Movie" or "Series" && OverlayRuntime.ExtraMetadata) || row.BackdropImageTags is { Length: >0 })) continue;
                candidates.TryAdd(row.Id,(row,new(row.Id,kind,row.Name,row.ProductionYear,row.SeriesId,row.ParentIndexNumber,row.IndexNumber,true)));
                if (candidates.Count>=16) break;
            }
            if (candidates.Count==0) return;
            foreach(var q in lookup.GridCandidates(candidates.Values.Select(x=>x.Lookup)))
            {
                if (!PosterCache.Enabled || !OverlayRuntime.GridArtwork) continue;
                var dto=candidates[q.Id].Dto;
                if (!(dto.ImageTags?.ContainsKey(ImageType.Primary) ?? false) && posters.Advertise(q.Id,null,q.Kind=="Episode",q) is string tag)
                { dto.ImageTags ??= new(); dto.ImageTags.TryAdd(ImageType.Primary,tag); }
                if (q.Kind is "Movie" or "Series" && OverlayRuntime.ExtraMetadata && dto.BackdropImageTags is not { Length: >0 } &&
                    posters.Advertise(q.Id,null,false,q,ImageType.Backdrop) is string backdrop)
                    dto.BackdropImageTags=[backdrop];
            }
        }
        catch (Exception) { /* Do not break a native list response. */ }
    }
}
