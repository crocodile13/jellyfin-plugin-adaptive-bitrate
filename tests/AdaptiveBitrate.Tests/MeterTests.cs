using System;
using System.Linq;
using AdaptiveBitrate.Core;
using Xunit;

namespace AdaptiveBitrate.Tests;

public class MeterTests
{
    // échelle d'un fichier à 8 Mb/s : 8,1 · 4,5 · 2,5 · 1,5 · 0,9 Mb/s (débits annoncés, audio compris)
    private static readonly int[] Ladder = { 8_100_000, 4_500_000, 2_500_000, 1_500_000, 900_000 };

    /// <summary>Taille d'un segment de 4 s à la qualité <paramref name="rung"/> (octets).</summary>
    private static long Bytes(int rung) => Ladder[rung] / 8 * 4;

    /// <summary>
    /// Un lecteur réel : il demande le segment <paramref name="seg"/> à <paramref name="t"/>, le serveur l'envoie aussitôt,
    /// et la demande suivante arrive quand il est livré à <paramref name="mbps"/> Mb/s. Renvoie l'instant de cette demande.
    /// </summary>
    private static double Step(Meter g, int rung, ref int seg, double t, double mbps)
    {
        g.Request(seg, 4, t);
        g.Sending(seg, Bytes(rung), t, t, 0);
        seg++;
        return t + (Bytes(rung) * 8 / (mbps * 1e6));
    }

    [Fact]
    public void TheDeliveryTimeIsMeasuredFromTheSendToTheNextRequest()
    {
        var g = new Meter();
        int seg = 0;
        double t = Step(g, 0, ref seg, 0, 20);
        Assert.Null(g.Floor);                                                       // livraison pas encore close
        g.Request(seg, 4, t);
        Assert.InRange(g.Floor!.Value, 19.9e6, 20.1e6);                             // le temps de livraison, pas d'envoi
        Assert.Null(g.Rate);                                                        // livrée plus vite que la vidéo : un minimum
    }


    [Fact]
    public void ADeliveryFasterThanTheVideoIsOnlyAMinimumAndAPauseIsNotAMeasure()
    {
        var g = new Meter();
        int seg = 0;
        double t = 0;
        // 1,6 Mb/s, qualité à 0,9 : le lien suit ; la livraison compte aussi le rythme du lecteur : un minimum
        for (int i = 0; i < 6; i++) { t = Step(g, 4, ref seg, t, 1.6); }
        g.Request(seg, 4, t);
        Assert.InRange(g.Floor!.Value, 1.59e6, 1.61e6);
        Assert.Null(g.Rate);
        Assert.Equal(0, g.Samples);
        // tampon plein : une demande toutes les 4 s ; le minimum ne baisse pas pour autant
        g.Sending(seg, Bytes(4), t, t, 1.2);                                           // 1,2 s d'attente de l'encodeur
        for (int i = 0; i < 3; i++) { t += 4; seg++; g.Request(seg, 4, t); g.Sending(seg, Bytes(4), t, t, 1.2); }
        Assert.InRange(g.Floor!.Value, 1.59e6, 1.61e6);
        Assert.Null(g.Rate);
        Assert.InRange(g.EncoderLoad!.Value, 0.29, 0.31);                           // 1,2 s par segment de 4 s
        // longue pause de la lecture : écartée
        g.Request(seg + 1, 4, t + 120);
        Assert.Equal("pause", g.Deliveries.Last().Kind);
        Assert.Null(g.Rate);
        // un saut en avant (recherche, ou segment manquant)
        Assert.Equal(0, g.Jumps);
        g.Request(seg + 5, 4, t + 121);
        Assert.Equal(1, g.Jumps);
    }

    [Fact]
    public void TheLinksRateIsKnownOnlyWhileItHoldsTheDeliveriesBack()
    {
        var g = new Meter();
        int seg = 0;
        double t = 0;
        for (int i = 0; i < 3; i++) { t = Step(g, 2, ref seg, t, 50); }           // réseau libre : 50 Mb/s
        g.Request(seg, 4, t);
        Assert.InRange(g.Floor!.Value, 49e6, 51e6);
        // le lecteur n'avance plus qu'au rythme de la vidéo : toujours rien qui dise que le lien freine
        for (int i = 0; i < 3; i++) { g.Sending(seg++, Bytes(2), t, t, 0); t += 4; g.Request(seg, 4, t); }
        Assert.Null(g.Rate);
        Assert.Equal(new[] { "minimum", "minimum", "minimum" }, g.Deliveries.TakeLast(3).Select(x => x.Kind));
        // réseau à 1,6 Mb/s : chaque segment met 6,25 s pour 4 s de vidéo, le lien freine : son débit
        for (int i = 0; i < 3; i++) { g.Sending(seg++, Bytes(2), t, t, 0); t += Bytes(2) * 8 / 1.6e6; g.Request(seg, 4, t); }
        Assert.InRange(g.Rate!.Value, 1.55e6, 1.65e6);
        // le réseau revient : plus de débit du lien, le minimum suffit
        t = Step(g, 2, ref seg, t, 50);
        g.Request(seg, 4, t);
        Assert.Null(g.Rate);
    }

    [Fact]
    public void AVerySlowDeliveryIsAMeasureWhenTheLinkHeldTheWriteAndAnInitSegmentIsIgnored()
    {
        var g = new Meter();
        g.Request(0, 4, 0);
        // réseau effondré : 4 Mo en 80 s, l'écriture a duré presque tout ce temps (le système n'avalait plus)
        g.Sending(0, Bytes(0), 0, 78, 0);
        g.Request(1, 4, 80);
        Assert.True(g.Rate is double, string.Join(";", g.Deliveries) + " samples " + g.Samples);
        Assert.InRange(g.Rate!.Value, 0.39e6, 0.42e6);
        Assert.Equal("lien", g.Deliveries.Last().Kind);
        // la même durée, écriture immédiate : lecture en pause, écartée
        g.Sending(1, Bytes(0), 80, 80, 0);
        g.Request(2, 4, 160);
        Assert.Equal("pause", g.Deliveries.Last().Kind);
        // en-tête d'initialisation fMP4 (segment -1) : ni mesure ni vidéo
        int n = g.Deliveries.Count;
        g.Sending(-1, 1000, 160, 160, 0);
        g.Request(3, 4, 160.01);
        Assert.Equal(n, g.Deliveries.Count);
    }

    [Fact]
    public void ADeliveryAsLongAsTheSegmentLowersTheEstimateWhenThePlayersLeadFalls()
    {
        var g = new Meter();
        int seg = 0;
        double t = 0;
        for (int i = 0; i < 6; i++) { t = Step(g, 2, ref seg, t, 50); }           // 50 Mb/s, l'avance grandit
        g.Request(seg, 4, t);
        Assert.InRange(g.Floor!.Value, 49e6, 51e6);
        // le lien tombe à 0,9 × le débit de la marche : chaque segment met 4,4 s, l'avance fond de 0,4 s par segment
        double slow = Ladder[2] * 0.9;
        for (int i = 0; i < 8; i++) { g.Sending(seg, Bytes(2), t, t, 0); t += Bytes(2) * 8 / slow; g.Request(++seg, 4, t); }
        Assert.True(g.Rate < 3e6, $"rate {g.Rate}");
    }

    [Fact]
    public void LeadFollowsTheRequestRhythmAndRestartsAfterASeekOrAPause()
    {
        var g = new Meter();
        g.Request(0, 4, 0);
        g.Request(1, 4, 0.5);
        g.Request(2, 4, 1);
        Assert.InRange(g.Lead!.Value, 10.9, 11.1);                                  // 12 s demandées en 1 s
        g.Request(3, 4, 9);
        Assert.InRange(g.Lead!.Value, 6.9, 7.1);                                    // il consomme : 16 s demandées en 9 s
        g.Request(3, 4, 9.2);                                                       // le segment en cours redemandé dans une autre qualité
        Assert.InRange(g.Lead!.Value, 6.7, 6.9);                                    // pas compté deux fois
        g.Request(40, 4, 10);                                                       // saut : repart de zéro
        Assert.InRange(g.Lead!.Value, 3.9, 4.1);
        Assert.Equal(0, g.Samples);
        g.Request(41, 4, 60);                                                       // longue pause : repart de zéro
        Assert.InRange(g.Lead!.Value, 3.9, 4.1);
    }
}
