using System;
using System.Linq;
using AdaptiveBitrate.Core;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AdaptiveBitrate;

/// <summary>
/// Protection du serveur (<see cref="Guard"/>) branchée sur Jellyfin : encodages vidéo en cours (sessions de Jellyfin),
/// lectures adaptatives dont l'encodage ne suit plus (mesure du plugin), disjoncteur sur les encodages en échec,
/// accélération matérielle et cœurs. Toute lecture impossible de l'état de Jellyfin : aucune mesure ne bloque.
/// </summary>
public sealed class ServerGuard
{
    private readonly ISessionManager _jellyfin;
    private readonly IServerConfigurationManager _config;
    private readonly Sessions _sessions;
    private readonly ILogger<ServerGuard> _logger;
    private readonly Breaker _breaker = new();

    public ServerGuard(ISessionManager jellyfin, IServerConfigurationManager config, Sessions sessions, ILogger<ServerGuard> logger)
    {
        _jellyfin = jellyfin;
        _config = config;
        _sessions = sessions;
        _logger = logger;
    }

    /// <summary>Dernière lecture qui n'a pas reçu l'échelle complète : quand, et pourquoi (texte français).</summary>
    public static (DateTime At, string Reason)? LastLimit { get; private set; }

    private static double Now() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    /// <summary>Charge du serveur à cet instant.</summary>
    public ServerLoad Load()
    {
        int encodes = 0;
        try
        {
            // un encodage vidéo par lecture au plus (Jellyfin arrête l'ancien au changement de qualité) ; vidéo copiée exclue
            encodes = _jellyfin.Sessions.Count(s => s.TranscodingInfo is { IsVideoDirect: false });
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Adaptive Bitrate: Jellyfin's sessions could not be read for the server guard");
        }

        bool hardware = false;
        try
        {
            hardware = _config.GetEncodingOptions().HardwareAccelerationType != HardwareAccelerationType.none;
        }
        catch (Exception)
        {
            // inconnue : comptée sans accélération (le plafond le plus prudent)
        }

        return new ServerLoad(encodes, _sessions.Slow(TimeSpan.FromSeconds(30)), _breaker.IsOpen(Now()), hardware, Environment.ProcessorCount);
    }

    /// <summary>Ce que reçoit une nouvelle lecture ; noté pour la page quand elle n'a pas l'échelle complète.</summary>
    public (Admission Admission, string? Reason) Admit(GuardOptions options)
    {
        var (admission, reason) = Guard.Admit(options, Load());
        if (reason is not null)
        {
            bool quiet = LastLimit is { } last && DateTime.UtcNow - last.At < TimeSpan.FromMinutes(10) && last.Reason == reason;
            LastLimit = (DateTime.UtcNow, reason);
            _logger.Log(quiet ? LogLevel.Debug : LogLevel.Information, "Adaptive Bitrate: server guard, {Admission} ({Reason})", admission, Texts.T(reason, "en"));
        }

        return (admission, reason);
    }

    /// <summary>Un segment transcodé n'a pas pu être servi (encodage en échec).</summary>
    public void Failed() => _breaker.Fail(Now());

    /// <summary>Le disjoncteur est ouvert.</summary>
    public bool BreakerOpen => _breaker.IsOpen(Now());

    /// <summary>Encodages en échec dans la fenêtre du disjoncteur.</summary>
    public int RecentFailures => _breaker.Recent(Now());
}
