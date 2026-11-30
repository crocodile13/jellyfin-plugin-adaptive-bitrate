using System;
using System.Linq;
using System.Threading.Tasks;
using AdaptiveBitrate.Core;
using Jellyfin.Data;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.AdaptiveBitrate;

/// <summary>
/// Option « flux adaptatif plutôt que lecture directe » (coupée par défaut) : pour un lecteur concerné, la demande de
/// lecture (/Items/{id}/PlaybackInfo) est faite sans lecture directe du fichier. Jellyfin propose alors un flux HLS (vidéo
/// copiée quand c'est possible, donc presque sans calcul), auquel l'échelle de qualités s'ajoute : une baisse du réseau
/// fait descendre la qualité au lieu d'arrêter l'image. Le paramètre de la requête l'emporte sur celui du corps. Seulement
/// pour une vidéo : un morceau de musique ou un livre audio gardent leur lecture directe (aucune échelle pour le son seul),
/// une chaîne en direct aussi (pas d'échelle pour un flux en direct).
/// </summary>
public sealed class PlaybackInfoFilter : IAsyncActionFilter, IOrderedFilter
{
    private readonly IUserManager _users;
    private readonly INetworkManager _network;
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly IServerConfigurationManager _config;
    private readonly ILogger<PlaybackInfoFilter> _logger;
    private readonly Sessions _sessions;
    private readonly ServerGuard _guard;

    public PlaybackInfoFilter(IUserManager users, INetworkManager network, ILibraryManager library, IMediaSourceManager sources, IServerConfigurationManager config, Sessions sessions, ServerGuard guard, ILogger<PlaybackInfoFilter> logger)
    {
        _guard = guard;
        _sessions = sessions;
        _config = config;
        _logger = logger;
        _users = users;
        _network = network;
        _library = library;
        _sources = sources;
    }

    /// <inheritdoc />
    public int Order => int.MaxValue - 50;

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor d && d.ControllerName == "MediaInfo" && d.ActionName == "GetPostedPlaybackInfo"
            && Plugin.Instance?.Configuration is { } cfg && cfg.AdaptiveStream != AdaptiveStream.Off
            && d.MethodInfo.GetParameters().Any(p => p.Name == "enableDirectPlay")
            && context.ActionArguments.TryGetValue("itemId", out var id) && id is Guid itemId && _library.GetItemById(itemId) is Video
            && !(context.ActionArguments.TryGetValue("liveStreamId", out var live) && live is string { Length: > 0 }))
        {
            var http = context.HttpContext;
            bool local = _network.IsInLocalNetwork(http.GetNormalizedRemoteIP());
            var user = Guid.TryParse(http.User.FindFirst("Jellyfin-UserId")?.Value, out var g) ? _users.GetUserById(g) : null;
            bool transcode = user is not null && user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.EnableVideoPlaybackTranscoding);
            var request = new PlaybackRequest(local, false, http.User.FindFirst("Jellyfin-Client")?.Value, transcode);
            var source = Source(itemId, context.ActionArguments.TryGetValue("mediaSourceId", out var ms) ? ms as string : null);
            long bitrate = source?.Bitrate ?? 0;
            if (Policy.Skip(cfg.Enabled, cfg.Scope, Policy.ParseClients(cfg.ExcludedClients), request) is null
                && Policy.PreferAdaptive(cfg.AdaptiveStream, bitrate, PlayerMax(context), cfg.DirectHeadroom))
            {
                // protection du serveur : un serveur qui ne suit plus garde la lecture directe (comme sans le plugin)
                var guard = cfg.GuardOptions();
                var (admission, _) = _guard.Admit(guard);
                // place pour les segments : sinon la lecture directe reste (un dossier des transcodages plein casse la lecture)
                var e = _config.GetEncodingOptions();
                long need = Policy.DiskNeeded(source?.Size ?? 0, bitrate, e.EnableSegmentDeletion, e.SegmentKeepSeconds, e.EnableThrottling, e.ThrottleDelaySeconds);
                long free = TranscodeFree(_config);
                // les autres lectures en cours écrivent au même endroit : chacune compte pour autant
                int others = _sessions.Active(TimeSpan.FromSeconds(45));   // une lecture tout juste finie ne compte plus
                if (admission == Admission.Refused)
                {
                    // la lecture directe reste : rien ne s'encode
                }
                else if (!(guard.Enabled && guard.Disk) || Policy.EnoughDisk(free, need * (1 + others)))
                {
                    context.ActionArguments["enableDirectPlay"] = false;
                }
                else
                {
                    bool quiet = LastDiskRefusal is DateTime last && DateTime.UtcNow - last < TimeSpan.FromMinutes(10);
                    LastDiskRefusal = DateTime.UtcNow;
                    _logger.Log(quiet ? LogLevel.Debug : LogLevel.Warning, "Adaptive Bitrate: direct play kept, the transcode folder has {Free} MB free and the adaptive stream needs about {Need} MB (enable segment deletion in Jellyfin's transcoding settings)", free / 1_000_000, need / 1_000_000);
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>Dernière fois que la lecture directe a été gardée faute de place pour les transcodages (page : alerte).</summary>
    public static DateTime? LastDiskRefusal { get; private set; }

    /// <summary>Place libre du dossier des transcodages (octets ; -1 = inconnue).</summary>
    public static long TranscodeFree(IServerConfigurationManager config)
    {
        try
        {
            var path = config.GetTranscodePath();
            return string.IsNullOrEmpty(path) ? -1 : new System.IO.DriveInfo(System.IO.Path.GetFullPath(path)).AvailableFreeSpace;
        }
        catch (Exception)
        {
            return -1;   // inconnue : pas de garde-fou plutôt qu'une lecture refusée
        }
    }

    /// <summary>Source principale de la vidéo, ou null.</summary>
    private MediaBrowser.Model.Dto.MediaSourceInfo? Source(Guid itemId, string? mediaSourceId)
    {
        if (_library.GetItemById(itemId) is not BaseItem item)
        {
            return null;
        }

        var all = _sources.GetStaticMediaSources(item, false);
        return all.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault();
    }

    /// <summary>Débit maximal annoncé par le lecteur : paramètre de la requête, sinon champ du corps (comme Jellyfin).</summary>
    private static long? PlayerMax(ActionExecutingContext context)
    {
        if (context.ActionArguments.TryGetValue("maxStreamingBitrate", out var q) && q is int v && v > 0)
        {
            return v;
        }

        try
        {
            var body = context.ActionArguments.Values.FirstOrDefault(x => x?.GetType().Name == "PlaybackInfoDto");
            return body?.GetType().GetProperty("MaxStreamingBitrate")?.GetValue(body) is int b && b > 0 ? b : null;
        }
        catch (Exception)
        {
            return null;   // forme inattendue : débit inconnu, lecture directe gardée
        }
    }
}
