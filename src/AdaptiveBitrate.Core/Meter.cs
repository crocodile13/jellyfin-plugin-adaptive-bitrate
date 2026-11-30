using System;
using System.Collections.Generic;
using System.Linq;

namespace AdaptiveBitrate.Core;

/// <summary>Une livraison de segment mesurée (diagnostic).</summary>
/// <param name="Bytes">Taille du segment.</param>
/// <param name="Seconds">Du début de l'envoi à la demande du segment suivant.</param>
/// <param name="Lead">Avance du lecteur quand il a demandé ce segment (secondes).</param>
/// <param name="Kind">« lien » (le lien freinait : son débit), « minimum » (le lien suivait) ou « pause » (écartée).</param>
public sealed record Delivery(long Bytes, double Seconds, double Lead, string Kind);

/// <summary>
/// Mesure d'une lecture par le serveur, segment par segment (le lecteur choisit seul sa qualité ; le serveur ne fait que
/// mesurer, pour la page d'état, la surcouche de diagnostic et la protection du serveur). Débit : le lecteur ne demande un
/// segment qu'une fois le précédent reçu en entier ; le temps entre le début de l'envoi d'un segment et la demande du
/// suivant est donc son temps de livraison réel, tampons du système, proxy et VPN compris (chronométrer l'envoi seul ne
/// mesure que la copie dans le tampon d'envoi du système : environ 1 Go/s pour un segment de 1 Mo, quelle que soit la
/// connexion). Une demande retardée par le lecteur lui-même (tampon plein) n'est pas une mesure : écartée. Avance du
/// lecteur : durée de vidéo demandée moins temps écoulé (une pause ou un saut repart de zéro). Attente de l'encodeur :
/// temps entre la demande d'un segment et le début de son envoi, hors du débit. Pur : l'horloge est passée par l'appelant.
/// </summary>
public sealed class Meter
{
    private const int Window = 3;   // segments du débit lissé
    /// <summary>Mesures de débit gardées.</summary>
    public const int Spread = 6;

    private static readonly object StartupLock = new();
    private static double _startup = double.NaN;
    private static readonly Queue<double> StartupSamples = new();

    private readonly Queue<double> _rates = new();   // livraisons freinées par le lien (débit du lien)
    private readonly Queue<double> _floor = new();   // toutes les livraisons (minimum du débit du lien)
    private bool _slowNow;                           // la dernière livraison a été freinée par le lien
    private double _segment = 3;
    private long _sentBytes;
    private double _sentStart = double.NaN, _sentEnd = double.NaN, _sentSeconds, _sentLead;
    private readonly Queue<double> _leads = new();   // avance du lecteur à ses dernières demandes
    private int _sentSegment = -10;
    private readonly Queue<double> _waits = new();
    private readonly Queue<Delivery> _raw = new();
    private double _anchorWall = double.NaN, _anchorMedia, _media, _lastRequest = double.NaN;
    private int _lastSegment = -2;

    /// <summary>Débit d'envoi lissé (bits/s) sur les derniers segments, ou null avant la première mesure.</summary>
    /// <remarks>
    /// Seulement quand le lien est en train de freiner (dernière livraison plus lente que la vidéo du segment) : c'est le
    /// seul cas où la mesure du serveur vaut le débit du lien. Sinon null : la livraison comprend aussi le rythme propre
    /// du lecteur (traitement, tampon ; relevé au banc : environ 3 s par segment sur un réseau libre), elle ne donne qu'un
    /// minimum (<see cref="Floor"/>).
    /// </remarks>
    public double? Rate => _slowNow && _rates.Count > 0 ? Harmonic(_rates.Skip(Math.Max(0, _rates.Count - Window))) : null;

    /// <summary>Débit minimal prouvé par les dernières livraisons (bits/s ; le lien va au moins aussi vite), ou null.</summary>
    public double? Floor => _floor.Count > 0 ? _floor.Max() : null;

    // moyenne harmonique : prudente (la livraison la plus lente pèse le plus)
    private static double Harmonic(IEnumerable<double> rates)
    {
        int n = 0;
        double inv = 0;
        foreach (var r in rates)
        {
            n++;
            inv += 1 / r;
        }

        return n / inv;
    }

    /// <summary>
    /// Temps de démarrage d'un encodage sur ce serveur (secondes, lissé sur les changements de qualité de toutes les
    /// lectures), ou null avant le premier : rapide avec une carte graphique, plus lent sur le processeur.
    /// </summary>
    public static double? Startup
    {
        get
        {
            lock (StartupLock)
            {
                return double.IsNaN(_startup) ? null : _startup;
            }
        }
    }

    /// <summary>
    /// Premier segment d'une nouvelle qualité servi après <paramref name="seconds"/> secondes d'attente. Moins de 50 ms :
    /// le segment était déjà sur le disque (l'encodage de cette qualité avait pris de l'avance avant d'être arrêté, mesuré
    /// au banc : 2 ms), aucun encodage n'a démarré ; pas une mesure.
    /// </summary>
    public static void ReportStartup(double seconds)
    {
        if (!(seconds >= 0.05) || !double.IsFinite(seconds) || seconds > 120)
        {
            return;
        }

        lock (StartupLock)
        {
            _startup = double.IsNaN(_startup) ? seconds : (0.7 * _startup) + (0.3 * seconds);
            StartupSamples.Enqueue(seconds);
            while (StartupSamples.Count > 10)
            {
                StartupSamples.Dequeue();
            }
        }
    }

    /// <summary>Dernières mesures brutes du démarrage d'un encodage (secondes, la plus ancienne d'abord ; diagnostic).</summary>
    public static double[] RecentStartups()
    {
        lock (StartupLock)
        {
            return StartupSamples.ToArray();
        }
    }

    /// <summary>Remet à zéro le temps de démarrage mesuré (tests).</summary>
    public static void ResetStartup()
    {
        lock (StartupLock)
        {
            _startup = double.NaN;
            StartupSamples.Clear();
        }
    }

    /// <summary>Livraisons freinées par le lien gardées (celles qui donnent son débit).</summary>
    public int Samples => _rates.Count;

    /// <summary>Livraisons qui ne donnent qu'un minimum (le lien suivait : le rythme est celui du lecteur).</summary>
    public int Bounds { get; private set; }

    /// <summary>Sauts en avant dans les demandes (recherche dans la vidéo, ou segment manquant : un trou dans le flux).</summary>
    public int Jumps { get; private set; }

    /// <summary>
    /// Attente moyenne de l'encodeur par seconde de vidéo sur les derniers segments (0 = segments prêts ; 1 = l'encodage
    /// avance au temps réel, sans marge ; au-delà, il ne suit pas), ou null avant la première mesure.
    /// </summary>
    public double? EncoderLoad => _waits.Count > 0 ? _waits.Average() : null;

    /// <summary>Dernières livraisons mesurées (diagnostic : octets, durée, avance du lecteur, verdict).</summary>
    public IReadOnlyList<Delivery> Deliveries => _raw.ToList();

    /// <summary>Durée des segments (secondes, la dernière demandée).</summary>
    public double SegmentSeconds => _segment;

    /// <summary>Avance estimée du lecteur (secondes de vidéo demandées d'avance sur le temps écoulé), ou null au départ.</summary>
    public double? Lead { get; private set; }

    /// <summary>Le lecteur demande le segment <paramref name="segment"/> (durée <paramref name="seconds"/>) à l'instant <paramref name="now"/> (secondes).</summary>
    public void Request(int segment, double seconds, double now)
    {
        if (seconds > 0)
        {
            _segment = seconds;
        }

        Measure(segment, now);
        Follow(segment, seconds, now);
    }

    /// <summary>
    /// Le segment <paramref name="segment"/> est parti : <paramref name="bytes"/> octets, envoi de <paramref name="start"/> à
    /// <paramref name="end"/> (même horloge que <see cref="Request"/> ; la fin est celle de l'écriture dans le système, pas de
    /// la réception), après <paramref name="waited"/> secondes d'attente de l'encodeur. Sa durée de livraison se lit à la
    /// demande du segment suivant. Segment négatif (en-tête d'initialisation fMP4) : ni vidéo ni mesure.
    /// </summary>
    public void Sending(int segment, long bytes, double start, double end, double waited)
    {
        if (bytes <= 0 || !double.IsFinite(start) || segment < 0)
        {
            return;
        }

        _sentEnd = double.IsFinite(end) && end >= start ? end : start;

        _sentBytes = bytes;
        _sentStart = start;
        _sentSegment = segment;
        _sentSeconds = _segment;
        _sentLead = segment == _lastSegment ? Lead ?? 0 : 0;
        _leads.Enqueue(_sentLead);
        while (_leads.Count > 4)
        {
            _leads.Dequeue();
        }
        if (waited >= 0 && double.IsFinite(waited) && _segment > 0)
        {
            _waits.Enqueue(waited / _segment);
            while (_waits.Count > Window)
            {
                _waits.Dequeue();
            }
        }
    }

    // la demande du segment suivant clôt la livraison du précédent. Toute livraison donne un minimum du débit du lien
    // (elle compte aussi le rythme propre du lecteur). Elle en donne la valeur quand le lien freinait : livraison plus
    // longue que la vidéo du segment (le lecteur n'attend jamais autant de lui-même), écriture longue (le système
    // n'avalait plus), ou avance du lecteur qui fond. Démesurée sans aucun de ces signes : lecture en pause, écartée.
    private void Measure(int segment, double now)
    {
        if (double.IsNaN(_sentStart) || segment != _sentSegment + 1)
        {
            if (segment > _lastSegment + 1 && _lastSegment >= 0 && !double.IsNaN(_lastRequest))
            {
                Jumps++;
            }

            _sentStart = double.NaN;
            return;
        }

        double took = now - _sentStart, written = _sentEnd - _sentStart;
        _sentStart = double.NaN;
        if (took <= 0 || _sentSeconds <= 0)
        {
            return;
        }

        double rate = _sentBytes * 8 / Math.Max(took, 0.005);
        // l'écriture a duré une bonne part de la livraison : le système n'avalait plus, c'est le lien qui freine
        bool linkBound = written >= 0.5 * took;
        // l'avance du lecteur a fondu sur ses dernières demandes : il ne suit plus, ce n'est pas une attente de sa part
        bool falling = _leads.Count >= 4 && _sentLead < _leads.Peek() - (0.25 * _sentSeconds);
        bool tooLong = took > (4 * _sentSeconds) + 10;
        string kind;
        if (linkBound || (!tooLong && (took > 1.25 * _sentSeconds || (falling && took >= 0.8 * _sentSeconds))))
        {
            kind = "lien";
            _slowNow = true;
            Add(_rates, rate);
            Add(_floor, rate);
        }
        else if (tooLong)
        {
            kind = "pause";
        }
        else
        {
            // plus rapide que la vidéo, ou à peu près au même rythme : le lien suit ; minimum seulement
            kind = "minimum";
            _slowNow = false;
            Bounds++;
            Add(_floor, rate);
        }

        _raw.Enqueue(new Delivery(_sentBytes, Math.Round(took, 3), Math.Round(_sentLead, 1), kind));
        while (_raw.Count > 8)
        {
            _raw.Dequeue();
        }
    }

    private static void Add(Queue<double> q, double rate)
    {
        q.Enqueue(rate);
        while (q.Count > Spread)
        {
            q.Dequeue();
        }
    }

    // avance du lecteur : vidéo demandée depuis l'ancrage, moins le temps écoulé. Une demande en arrière de un ou deux
    // segments (le lecteur recharge le segment en cours dans une autre qualité) retire ce qui est redemandé ; un saut
    // (recherche dans la vidéo) repart de zéro ; une avance devenue négative (lecture en pause, ou coupure) repart de zéro
    // sans effacer la mesure du débit. Une livraison lente n'est pas une pause : elle fait seulement fondre l'avance.
    private void Follow(int segment, double seconds, double now)
    {
        int back = _lastSegment + 1 - segment;
        bool jump = !double.IsNaN(_anchorWall) && segment != _lastSegment + 1 && !(back is > 0 and <= 2);
        if (jump || double.IsNaN(_anchorWall))
        {
            _anchorWall = now;
            _anchorMedia = 0;
            _media = 0;
            if (jump)
            {
                _rates.Clear();
                _floor.Clear();
                _leads.Clear();
                _slowNow = false;
            }
        }
        else if (back is > 0 and <= 2)
        {
            _media = Math.Max(_anchorMedia, _media - (back * Math.Max(0, seconds)));
        }

        if (_media - _anchorMedia - (now - _anchorWall) < 0)
        {
            _anchorWall = now - (_media - _anchorMedia);
        }

        _media += Math.Max(0, seconds);
        Lead = _media - _anchorMedia - (now - _anchorWall);
        _lastSegment = segment;
        _lastRequest = now;
    }
}
