using System;
using System.Linq;
using System.Reflection;
using AdaptiveBitrate.Core;
using Jellyfin.Data;
using Jellyfin.Plugin.AdaptiveBitrate.Configuration;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AdaptiveBitrate.Api;

/// <summary>État du plugin (administration) et textes de la page.</summary>
[ApiController]
[Route("AdaptiveBitrate")]
public sealed class AdaptiveBitrateController : ControllerBase
{
    private readonly SwitchLog _log;
    private readonly Sessions _sessions;
    private readonly IUserManager _users;
    private readonly IServerConfigurationManager _config;
    private readonly ServerGuard _guard;

    public AdaptiveBitrateController(SwitchLog log, Sessions sessions, IUserManager users, IServerConfigurationManager config, ServerGuard guard)
    {
        _guard = guard;
        _log = log;
        _sessions = sessions;
        _users = users;
        _config = config;
    }

    /// <summary>
    /// Réglages d'encodage de Jellyfin qui pèsent sur l'échelle : accélération matérielle (chaque qualité plus basse est
    /// encodée ; sans carte graphique, par le processeur), limitation de l'encodage et suppression des segments (le
    /// mode automatique s'y adapte : il mesure le démarrage d'un encodage et l'avance du lecteur, ne lit pas ces réglages).
    /// </summary>
    private object? EncodingSettings()
    {
        try
        {
            var e = _config.GetEncodingOptions();
            return new
            {
                hardware = e.HardwareAccelerationType.ToString(), throttling = e.EnableThrottling, throttleDelay = e.ThrottleDelaySeconds,
                segmentDeletion = e.EnableSegmentDeletion, segmentKeep = e.SegmentKeepSeconds,
                transcodeFreeMb = PlaybackInfoFilter.TranscodeFree(_config) is var f && f >= 0 ? f / 1_000_000 : (long?)null,
                diskRefusal = PlaybackInfoFilter.LastDiskRefusal,
                // lectures simultanées possibles en flux adaptatif (film de 2 h), à quelques débits courants
                capacity = new[] { 8, 20, 40 }.Select(m => new { mbps = m, streams = Policy.Capacity(PlaybackInfoFilter.TranscodeFree(_config), m * 1_000_000L, 2, e.EnableSegmentDeletion, e.SegmentKeepSeconds, e.EnableThrottling, e.ThrottleDelaySeconds) }),
            };
        }
        catch (Exception)
        {
            return null;   // forme inattendue : la page n'affiche rien
        }
    }

    /// <summary>État de la protection du serveur : charge mesurée, plafond appliqué, disjoncteur, dernière limite.</summary>
    private object GuardState(string? lang)
    {
        var o = Plugin.Instance?.Configuration.GuardOptions() ?? new GuardOptions().Sanitized();
        var l = _guard.Load();
        return new
        {
            enabled = o.Enabled, encodes = l.VideoEncodes, max = o.Enabled && o.Encodes ? Guard.MaxEncodes(o, l) : null, hardware = l.Hardware, cores = l.Cores,
            slow = l.SlowEncodes, breakerOpen = l.BreakerOpen, failures = _guard.RecentFailures,
            lastLimit = ServerGuard.LastLimit is { } x ? new { at = x.At, reason = Texts.T(x.Reason, lang) } : null,
        };
    }

    /// <summary>Mesure du serveur pour une lecture (débit d'envoi, avance du lecteur, attente de l'encodeur), ou null.</summary>
    private object? Measure(string session)
    {
        if (_sessions.Get(session) is not { } s)
        {
            return null;
        }

        lock (s)
        {
            var g = s.Meter;
            return new
            {
                // débit du lien quand il freine les livraisons ; sinon seulement un minimum (le lien suit)
                rateKbps = g.Rate is double r ? (int)(r / 1000) : (int?)null, floorKbps = g.Floor is double f ? (int)(f / 1000) : (int?)null, lead = g.Lead is double l ? Math.Round(l, 1) : (double?)null,
                rung = s.LastRung, samples = g.Samples,
                bounds = g.Bounds, jumps = g.Jumps, deliveries = g.Deliveries.Select(x => new { bytes = x.Bytes, seconds = x.Seconds, lead = x.Lead, kind = x.Kind }), segment = Math.Round(g.SegmentSeconds, 1),
                encoderWait = g.EncoderLoad is double w ? Math.Round(w * g.SegmentSeconds, 2) : (double?)null,
                startup = Meter.Startup is double st ? Math.Round(st, 1) : (double?)null,
            };
        }
    }

    /// <summary>Script de la surcouche de diagnostic. Public, comme tout fichier de l'interface web ; ne montre rien sans réglage.</summary>
    [HttpGet("overlay.js")]
    [AllowAnonymous]
    [Produces("application/javascript")]
    public ActionResult OverlayScript()
    {
        var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.overlay.js");
        if (s is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(s, "application/javascript; charset=utf-8");
    }

    /// <summary>
    /// Surcouche de diagnostic : la lecture du compte connecté (qualités proposées, changements) et les textes de la
    /// surcouche ; refusé (403) si la surcouche n'est pas ouverte à ce compte. Une lecture d'un autre compte n'est jamais
    /// renvoyée (sauf à un administrateur) : seulement celle dont l'identifiant est donné, connue du journal et lancée par
    /// ce compte.
    /// </summary>
    [HttpGet("Session")]
    [Authorize]
    public ActionResult Session([FromQuery] string? playSessionId, [FromQuery] string? lang)
    {
        var cfg = Plugin.Instance?.Configuration;
        var user = Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var g) ? _users.GetUserById(g) : null;
        bool admin = user is not null && user.HasPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsAdministrator);
        bool allowed = cfg is { Enabled: true } && (cfg.DebugOverlay == DebugOverlay.Everyone || (cfg.DebugOverlay == DebugOverlay.Admins && admin));
        if (!allowed)
        {
            return StatusCode(403);
        }

        bool own = !string.IsNullOrEmpty(playSessionId) && (admin || (Guid.TryParse(_log.Owner(playSessionId), out var owner) && owner == g));
        var s = own ? _log.Get(playSessionId!) : null;
        return Ok(new
        {
            texts = Texts.Dictionary(lang),
            session = s is null ? null : new
            {
                title = s.Title, offers = s.Offers.Select(o => new { kbps = o.Kbps, resolution = o.Resolution }),
                steps = s.Steps.Select(p => new { at = p.At, kbps = p.VideoBitrate / 1000 }), down = s.Down, up = s.Up,
                server = Measure(s.Session),
            },
        });
    }

    /// <summary>Lectures récentes et leurs changements de qualité ; compatibilité avec Jellyfin.</summary>
    [HttpGet("Status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult Status([FromQuery] string? lang)
    {
        var version = typeof(MediaBrowser.Common.IApplicationHost).Assembly.GetName().Version ?? new Version(0, 0);
        bool tested = new Version(version.Major, version.Minor) >= Plugin.TestedFrom && new Version(version.Major, version.Minor) <= Plugin.TestedTo;
        return Ok(new
        {
            jellyfin = version.ToString(),
            tested,
            compatible = !HlsFilter.Incompatible,
            lastSkip = HlsFilter.LastSkip is { } s ? Texts.T(s, lang) : null,
            startup = Meter.Startup is double st ? Math.Round(st, 1) : (double?)null,
            startupSamples = Meter.RecentStartups().Select(x => Math.Round(x, 3)),
            encoding = EncodingSettings(),
            guard = GuardState(lang),
            sessions = _log.Recent().Select(x => new
            {
                title = x.Title, client = x.Client, offered = x.Offered, down = x.Down, up = x.Up,
                offers = x.Offers.Select(o => new { kbps = o.Kbps, resolution = o.Resolution }),
                server = Measure(x.Session),
                steps = x.Steps.Select(p => new { at = p.At, kbps = p.VideoBitrate / 1000 }),
            }),
        });
    }

    /// <summary>Textes de la page dans la langue demandée (dictionnaire complet ; français : vide).</summary>
    [HttpGet("I18n")]
    [Authorize(Policy = Policies.RequiresElevation)]
    public ActionResult I18n([FromQuery] string? lang)
    {
        var cfg = Plugin.Instance?.Configuration;
        string l = cfg?.Language switch
        {
            Configuration.UiLanguage.French => "fr",
            Configuration.UiLanguage.English => "en",
            Configuration.UiLanguage.German => "de",
            Configuration.UiLanguage.Spanish => "es",
            _ => Texts.Normalize(lang),
        };
        return Ok(new { lang = l, dict = Texts.Dictionary(l) });
    }
}
