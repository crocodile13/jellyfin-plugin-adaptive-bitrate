using System;
using System.Collections.Generic;
using System.Linq;

namespace AdaptiveBitrate.Core;

/// <summary>Réglages du pilotage par le serveur (bornés par <see cref="Sanitized"/>).</summary>
public sealed class GovernorOptions
{
    /// <summary>Le serveur pilote la qualité envoyée (sinon il ne fait que mesurer).</summary>
    public bool Enabled { get; set; }

    /// <summary>Après une descente, secondes avant de laisser remonter.</summary>
    public double HoldAfterDownSeconds { get; set; } = 30;

    /// <summary>
    /// Secondes au moins entre deux changements (sauf une descente demandée par le lecteur : toujours immédiate). 0 =
    /// automatique : 2,5 segments (le temps de voir si le réseau a vraiment changé), entre 6 et 30 s.
    /// </summary>
    public double MinChangeSeconds { get; set; }

    /// <summary>
    /// Descendre d'avance quand le débit mesuré ne suffit plus, avant que le tampon du lecteur ne se vide. Coupé par défaut :
    /// la mesure du serveur se lit à la demande du segment suivant, donc après le lecteur ; pas encore de gain mesuré.
    /// </summary>
    public bool AnticipateDown { get; set; }

    /// <summary>
    /// Marge de débit : une qualité n'est gardée ou atteinte que si le débit mesuré dépasse son débit × cette marge. 0 =
    /// automatique : 1 + deux fois la variabilité mesurée de la connexion (écart type / moyenne des derniers segments),
    /// entre 1,1 et 2 ; 1,25 tant qu'il n'y a pas trois mesures.
    /// </summary>
    public double Margin { get; set; }

    /// <summary>Segments mesurés au moins avant toute décision du serveur. 0 = automatique : de quoi couvrir 6 s de vidéo (1 à 5).</summary>
    public int MinSamples { get; set; }

    /// <summary>Copie bornée.</summary>
    public GovernorOptions Sanitized() => new()
    {
        Enabled = Enabled,
        HoldAfterDownSeconds = Finite(HoldAfterDownSeconds, 30, 0, 600),
        MinChangeSeconds = Finite(MinChangeSeconds, 0, 0, 300),
        AnticipateDown = AnticipateDown,
        Margin = Margin <= 0 || !double.IsFinite(Margin) ? 0 : Math.Clamp(Margin, 1.0, 3.0),
        MinSamples = Math.Clamp(MinSamples, 0, Governor.Spread),
    };

    private static double Finite(double v, double d, double lo, double hi) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : d;
}

/// <summary>Ce que le serveur décide pour un segment demandé.</summary>
public enum Verdict
{
    /// <summary>La qualité demandée par le lecteur.</summary>
    AsRequested,

    /// <summary>Le lecteur voulait remonter trop tôt (ou sans débit suffisant) : la qualité en cours est gardée.</summary>
    Held,

    /// <summary>Le débit mesuré ne suffit plus : une qualité plus basse, avant que le tampon ne se vide.</summary>
    Anticipated,
}

/// <summary>Une livraison de segment mesurée (diagnostic).</summary>
/// <param name="Bytes">Taille du segment.</param>
/// <param name="Seconds">Du début de l'envoi à la demande du segment suivant.</param>
/// <param name="Lead">Avance du lecteur quand il a demandé ce segment (secondes).</param>
/// <param name="Kind">« lien » (le lien freinait : son débit), « minimum » (le lien suivait) ou « pause » (écartée).</param>
public sealed record Delivery(long Bytes, double Seconds, double Lead, string Kind);

/// <summary>Décision pour un segment : la marche à servir (indice dans l'échelle, 0 = la plus haute) et pourquoi.</summary>
/// <param name="Rung">Marche servie.</param>
/// <param name="Verdict">Raison.</param>
public sealed record Decision(int Rung, Verdict Verdict);

/// <summary>
/// Mesure et pilotage d'une lecture par le serveur, segment par segment. Mesure du débit : le lecteur ne demande un
/// segment qu'une fois le précédent reçu en entier ; le temps entre le début de l'envoi d'un segment et la demande du
/// suivant est donc son temps de livraison réel, tampons du système, proxy et VPN compris (chronométrer l'envoi seul ne
/// mesure que la copie dans le tampon d'envoi du système : environ 1 Go/s pour un segment de 1 Mo, quelle que soit la
/// connexion). Une demande retardée par le lecteur lui-même (tampon plein) n'est pas une mesure : écartée. Avance du
/// lecteur : durée de vidéo demandée moins temps écoulé (une pause ou un saut repart de zéro). Attente de l'encodeur :
/// temps entre la demande d'un segment et le début de son envoi, hors du débit. Pilotage (si activé) : une descente demandée par
/// le lecteur est toujours servie tout de suite ; une remontée attend <see cref="GovernorOptions.HoldAfterDownSeconds"/>
/// après une descente, se fait d'une marche à la fois et seulement si le débit mesuré la permet ; et, si le débit ne
/// suffit plus pour la qualité en cours, le serveur descend d'avance, pendant que le lecteur a encore de l'avance (le
/// nouvel encodage démarre à l'abri de son tampon ; Jellyfin arrête l'ancien : jamais deux encodages pour une lecture).
/// Pur : l'horloge est passée par l'appelant.
/// </summary>
public sealed class Governor
{
    private const int Window = 3;   // segments du débit lissé
    /// <summary>Mesures gardées (variabilité de la marge automatique ; plafond des segments mesurés avant de décider).</summary>
    public const int Spread = 6;

    private static readonly object StartupLock = new();
    private static double _startup = double.NaN;
    private static readonly Queue<double> StartupSamples = new();

    private readonly IReadOnlyList<int> _bandwidth;   // débit annoncé de chaque marche (bits/s), du plus haut au plus bas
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
    private double _lastChange = double.NegativeInfinity, _lastDown = double.NegativeInfinity;
    private double _anchorWall = double.NaN, _anchorMedia, _media, _lastRequest = double.NaN;
    private int _lastSegment = -2;
    private bool _holding;

    /// <param name="bandwidth">Débit annoncé de chaque marche (bits/s), de la plus haute à la plus basse.</param>
    /// <param name="apart">
    /// Marches dont les segments ne sont pas coupés aux mêmes instants que les autres (vidéo copiée : coupée aux images clés
    /// de la source) : jamais servies à la place d'une autre, ni remplacées (un segment n de l'une ne couvre pas le même
    /// passage que le segment n de l'autre : trou ou chevauchement). Null : aucune.
    /// </param>
    public Governor(IReadOnlyList<int> bandwidth, IReadOnlyList<bool>? apart = null)
    {
        _bandwidth = bandwidth;
        _apart = apart ?? new bool[bandwidth.Count];
        Current = 0;
    }

    private readonly IReadOnlyList<bool> _apart;

    // une marche peut être servie pour une demande d'une autre : mêmes coupes de segments
    private bool Swappable(int a, int b) => a == b || !((a < _apart.Count && _apart[a]) || (b < _apart.Count && _apart[b]));

    /// <summary>Marche servie en dernier.</summary>
    public int Current { get; private set; }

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

    /// <summary>Écart minimal entre deux changements réellement appliqué (réglé, ou automatique).</summary>
    public double MinChangeFor(GovernorOptions o) => o.MinChangeSeconds > 0 ? o.MinChangeSeconds : Math.Clamp(2.5 * _segment, 6, 30);

    /// <summary>Segments mesurés avant une décision, réellement appliqués.</summary>
    public int MinSamplesFor(GovernorOptions o) => o.MinSamples > 0 ? o.MinSamples : Math.Clamp((int)Math.Ceiling(6 / Math.Max(_segment, 0.5)), 1, 5);

    /// <summary>Marge de débit réellement appliquée (réglée, ou d'après la variabilité mesurée de la connexion).</summary>
    public double MarginFor(GovernorOptions o)
    {
        if (o.Margin > 0)
        {
            return o.Margin;
        }

        if (_rates.Count < 3)
        {
            return 1.25;
        }

        double mean = _rates.Average();
        double sd = Math.Sqrt(_rates.Sum(r => (r - mean) * (r - mean)) / _rates.Count);
        return 1 + Math.Clamp(2 * sd / mean, 0.1, 1.0);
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

    /// <summary>Remontées retenues : fois où le serveur a commencé à garder la qualité en cours (pas chaque segment gardé).</summary>
    public int Held { get; private set; }

    /// <summary>Descentes anticipées par le serveur.</summary>
    public int Anticipated { get; private set; }

    /// <summary>
    /// Le lecteur demande le segment <paramref name="segment"/> (durée <paramref name="seconds"/>) de la marche
    /// <paramref name="requested"/> à l'instant <paramref name="now"/> (secondes) : marche à servir.
    /// </summary>
    public Decision Decide(int requested, int segment, double seconds, double now, GovernorOptions options)
    {
        var o = options.Sanitized();
        requested = Math.Clamp(requested, 0, _bandwidth.Count - 1);
        if (seconds > 0)
        {
            _segment = seconds;
        }

        Measure(segment, now);
        Follow(segment, seconds, now);
        if (!o.Enabled)
        {
            return Serve(requested, Verdict.AsRequested, now);
        }

        int cur = Current;
        bool measured = _rates.Count >= MinSamplesFor(o) && Rate is double;
        double rate = Rate ?? 0;
        double margin = MarginFor(o), minChange = MinChangeFor(o);

        // le lecteur descend : toujours tout de suite (le retarder ferait des coupures)
        if (requested > cur)
        {
            return Serve(requested, Verdict.AsRequested, now);
        }

        // le débit ne suffit plus pour la qualité en cours : descendre d'avance, jusqu'à une marche qui passe, quand
        // l'avance du lecteur ne couvre plus le démarrage d'un encodage plus le téléchargement du segment suivant à ce
        // débit (avance inconnue : tout de suite)
        bool tight = Lead is not double lead || lead < (Startup ?? 2) + (_segment * _bandwidth[cur] / Math.Max(rate, 1)) + _segment;
        if (o.AnticipateDown && measured && rate < _bandwidth[cur] * margin && tight && now - _lastChange >= minChange && cur < _bandwidth.Count - 1)
        {
            int fit = cur + 1;
            while (fit < _bandwidth.Count - 1 && rate < _bandwidth[fit] * margin)
            {
                fit++;
            }

            int target = Math.Max(fit, requested);
            if (Swappable(target, requested))
            {
                Anticipated++;
                return Serve(target, Verdict.Anticipated, now);
            }
        }

        // le lecteur (ou le serveur) voudrait remonter : d'une marche à la fois, et seulement quand c'est sûr
        if (requested < cur)
        {
            bool early = now - _lastDown < o.HoldAfterDownSeconds || now - _lastChange < minChange;
            int next = cur - 1;
            bool fits = !measured || rate >= _bandwidth[next] * margin;
            if (!Swappable(early || !fits ? cur : next, requested))
            {
                return Serve(requested, Verdict.AsRequested, now);   // vidéo copiée d'un côté : la demande du lecteur
            }

            if (early || !fits)
            {
                if (!_holding)
                {
                    Held++;
                }

                _holding = true;
                return Serve(cur, Verdict.Held, now);
            }

            return Serve(next, next == requested ? Verdict.AsRequested : Verdict.Held, now);
        }

        return Serve(cur, Verdict.AsRequested, now);
    }

    /// <summary>
    /// Le segment <paramref name="segment"/> est parti : <paramref name="bytes"/> octets, envoi de <paramref name="start"/> à
    /// <paramref name="end"/> (même horloge que <see cref="Decide"/> ; la fin est celle de l'écriture dans le système, pas de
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

    private Decision Serve(int rung, Verdict v, double now)
    {
        if (v != Verdict.Held || rung != Current)
        {
            _holding = v == Verdict.Held && rung == Current;
        }

        if (rung != Current)
        {
            if (rung > Current)
            {
                _lastDown = now;
            }

            _lastChange = now;
            Current = rung;
        }

        return new Decision(rung, v);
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
