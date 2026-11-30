using System;
using System.Collections.Generic;

namespace AdaptiveBitrate.Core;

/// <summary>Protection du serveur : quelles mesures sont actives (bornées par <see cref="Sanitized"/>).</summary>
public sealed class GuardOptions
{
    /// <summary>Protection du serveur active (coupée : aucune des mesures ci-dessous).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Flux adaptatif à la place de la lecture directe seulement si le dossier des transcodages a la place.</summary>
    public bool Disk { get; set; } = true;

    /// <summary>Plafond d'encodages vidéo simultanés sur le serveur (tous ceux de Jellyfin, pas seulement les nôtres).</summary>
    public bool Encodes { get; set; } = true;

    /// <summary>Plafond réglé (0 = automatique : <see cref="Guard.AutoMaxEncodes"/>).</summary>
    public int MaxEncodes { get; set; }

    /// <summary>Pas de nouvelle échelle tant qu'un encodage d'une lecture adaptative ne suit plus le temps réel.</summary>
    public bool Slow { get; set; } = true;

    /// <summary>Disjoncteur : après plusieurs encodages en échec, plus d'échelle pendant un moment.</summary>
    public bool Failures { get; set; } = true;

    /// <summary>Serveur presque au plafond : échelle réduite à deux qualités (la plus haute et la plus basse).</summary>
    public bool Reduce { get; set; } = true;

    /// <summary>Copie bornée.</summary>
    public GuardOptions Sanitized() => new()
    {
        Enabled = Enabled, Disk = Disk, Encodes = Encodes, MaxEncodes = Math.Clamp(MaxEncodes, 0, 64), Slow = Slow, Failures = Failures, Reduce = Reduce,
    };
}

/// <summary>Charge du serveur au moment d'une nouvelle lecture.</summary>
/// <param name="VideoEncodes">Encodages vidéo en cours (vidéo copiée exclue : elle ne coûte presque rien).</param>
/// <param name="SlowEncodes">Encodages de lectures adaptatives qui ne suivent plus le temps réel.</param>
/// <param name="BreakerOpen">Le disjoncteur est ouvert (encodages en échec récents).</param>
/// <param name="Hardware">Accélération matérielle de l'encodage active dans Jellyfin.</param>
/// <param name="Cores">Cœurs du processeur.</param>
public sealed record ServerLoad(int VideoEncodes, int SlowEncodes, bool BreakerOpen, bool Hardware, int Cores);

/// <summary>Ce que reçoit une nouvelle lecture.</summary>
public enum Admission
{
    /// <summary>L'échelle complète.</summary>
    Full,

    /// <summary>Deux qualités seulement : la plus haute et la plus basse.</summary>
    Reduced,

    /// <summary>Le comportement normal de Jellyfin, comme sans le plugin.</summary>
    Refused,
}

/// <summary>
/// Protection du serveur. Règle : avec le plugin, le serveur ne doit jamais se porter plus mal que sans ; dans le doute,
/// une nouvelle lecture reçoit le comportement normal de Jellyfin. Une lecture déjà commencée n'est jamais touchée (le
/// lecteur choisit seul sa qualité dans l'échelle qu'il a reçue).
/// </summary>
public static class Guard
{
    /// <summary>
    /// Plafond automatique d'encodages vidéo simultanés, ou null (pas de plafond par le nombre). Sans accélération
    /// matérielle : un encodage d'une qualité de l'échelle (720p et moins pour la plupart) prend environ deux cœurs et
    /// demi ; au moins un. Avec : aucun plafond par le nombre (la capacité d'une carte ne se déduit pas de ce que le serveur
    /// sait) ; la lenteur mesurée et le disjoncteur protègent seuls.
    /// </summary>
    public static int? AutoMaxEncodes(bool hardware, int cores) => hardware ? null : Math.Max(1, (int)Math.Round(Math.Max(1, cores) / 2.5));

    /// <summary>Plafond appliqué (réglé, ou automatique), ou null.</summary>
    public static int? MaxEncodes(GuardOptions o, ServerLoad l) => o.MaxEncodes > 0 ? o.MaxEncodes : AutoMaxEncodes(l.Hardware, l.Cores);

    /// <summary>Ce que reçoit une nouvelle lecture, et pourquoi (texte français, null pour l'échelle complète).</summary>
    public static (Admission Admission, string? Reason) Admit(GuardOptions options, ServerLoad load)
    {
        var o = options.Sanitized();
        if (!o.Enabled)
        {
            return (Admission.Full, null);
        }

        if (o.Failures && load.BreakerOpen)
        {
            return (Admission.Refused, "encodages en échec récents (disjoncteur)");
        }

        if (o.Slow && load.SlowEncodes > 0)
        {
            return (Admission.Refused, "un encodage ne suit plus le temps réel");
        }

        if (o.Encodes && MaxEncodes(o, load) is int max)
        {
            if (load.VideoEncodes >= max)
            {
                return (Admission.Refused, "plafond d'encodages simultanés atteint");
            }

            // une seule place libre : une échelle courte (moins de changements, donc moins d'encodages relancés)
            if (o.Reduce && max >= 2 && load.VideoEncodes >= max - 1)
            {
                return (Admission.Reduced, "serveur presque au plafond d'encodages : deux qualités");
            }
        }

        return (Admission.Full, null);
    }

    /// <summary>
    /// Échelle réduite : des qualités ajoutées sous celle de Jellyfin (de la plus haute à la plus basse), seule la plus
    /// basse reste ; avec celle de Jellyfin, deux qualités.
    /// </summary>
    public static IReadOnlyList<T> Shorten<T>(IReadOnlyList<T> added) => added.Count <= 1 ? added : new[] { added[^1] };
}

/// <summary>
/// Disjoncteur : <see cref="Threshold"/> encodages en échec en <see cref="Window"/> secondes l'ouvrent pour
/// <see cref="Pause"/> secondes après le dernier. Mémoire bornée. Pur : l'horloge est passée par l'appelant.
/// </summary>
public sealed class Breaker
{
    /// <summary>Échecs qui ouvrent le disjoncteur.</summary>
    public const int Threshold = 3;

    /// <summary>Fenêtre de comptage (secondes).</summary>
    public const double Window = 300;

    /// <summary>Durée d'ouverture après le dernier échec (secondes).</summary>
    public const double Pause = 600;

    private readonly object _lock = new();
    private readonly Queue<double> _failures = new();
    private double _openUntil = double.NegativeInfinity;

    /// <summary>Un encodage a échoué à l'instant <paramref name="now"/> (secondes).</summary>
    public void Fail(double now)
    {
        lock (_lock)
        {
            _failures.Enqueue(now);
            while (_failures.Count > 0 && (_failures.Peek() < now - Window || _failures.Count > Threshold))
            {
                _failures.Dequeue();
            }

            if (_failures.Count >= Threshold)
            {
                _openUntil = now + Pause;
            }
        }
    }

    /// <summary>Ouvert à l'instant <paramref name="now"/>.</summary>
    public bool IsOpen(double now)
    {
        lock (_lock)
        {
            return now < _openUntil;
        }
    }

    /// <summary>Échecs comptés dans la fenêtre.</summary>
    public int Recent(double now)
    {
        lock (_lock)
        {
            int n = 0;
            foreach (var t in _failures)
            {
                if (t >= now - Window)
                {
                    n++;
                }
            }

            return n;
        }
    }
}
