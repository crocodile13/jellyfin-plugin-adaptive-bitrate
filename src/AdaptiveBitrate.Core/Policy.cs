using System;
using System.Collections.Generic;
using System.Linq;

namespace AdaptiveBitrate.Core;

/// <summary>Où l'échelle de qualités s'applique.</summary>
public enum Scope
{
    /// <summary>Lecteurs hors du réseau local seulement (le réseau local suffit presque toujours).</summary>
    Remote,

    /// <summary>Tous les lecteurs, réseau local compris (Wi-Fi faible, CPL).</summary>
    All,
}

/// <summary>Flux adaptatif à la place de la lecture directe du fichier.</summary>
public enum AdaptiveStream
{
    /// <summary>Selon la marge du réseau : lecture directe si le lecteur annonce assez de débit, flux adaptatif sinon.</summary>
    Auto,

    /// <summary>Jamais : la lecture directe reste possible.</summary>
    Off,

    /// <summary>Toujours, pour les lecteurs concernés.</summary>
    Always,
}

/// <summary>Ce que l'on sait d'une demande de lecture.</summary>
/// <param name="IsLocal">Le lecteur est dans le réseau local (selon Jellyfin).</param>
/// <param name="IsLiveStream">Chaîne en direct ou flux ouvert à la demande (pas d'échelle : ouvrir un flux est lent).</param>
/// <param name="Client">Nom de l'application (Jellyfin Web, Jellyfin Android TV…).</param>
/// <param name="CanTranscode">Le compte a le droit de transcoder la vidéo (les marches du dessous sont transcodées).</param>
public sealed record PlaybackRequest(bool IsLocal, bool IsLiveStream, string? Client, bool CanTranscode);

/// <summary>Décisions du plugin, sans effet de bord.</summary>
public static class Policy
{
    /// <summary>Raison pour laquelle l'échelle ne s'applique pas (texte français, clé de traduction), ou null : elle s'applique.</summary>
    public static string? Skip(bool enabled, Scope scope, IReadOnlyCollection<string> excludedClients, PlaybackRequest r)
    {
        if (!enabled)
        {
            return "plugin coupé";
        }

        if (r.IsLiveStream)
        {
            return "flux en direct";
        }

        if (scope == Scope.Remote && r.IsLocal)
        {
            return "lecteur du réseau local";
        }

        if (!r.CanTranscode)
        {
            return "transcodage vidéo interdit au compte";
        }

        if (r.Client is { Length: > 0 } c && excludedClients.Any(x => x.Trim().Length > 0 && c.Contains(x.Trim(), StringComparison.OrdinalIgnoreCase)))
        {
            return "application exclue";
        }

        return null;
    }

    /// <summary>
    /// Flux adaptatif plutôt que lecture directe ? Automatique : oui quand le débit maximal annoncé par le lecteur (son test
    /// de débit, ou la limite réglée par l'utilisateur) n'a pas au moins <paramref name="headroom"/> fois le débit du
    /// fichier : une baisse du réseau arrêterait l'image en lecture directe, alors que le flux adaptatif descend d'une
    /// qualité (vidéo copiée telle quelle tant que le réseau suit). Débit annoncé ou débit du fichier inconnu : lecture
    /// directe (rien ne dit qu'elle est en danger).
    /// </summary>
    /// <param name="mode">Réglage.</param>
    /// <param name="fileBitrate">Débit du fichier (bits/s ; 0 = inconnu).</param>
    /// <param name="playerMax">Débit maximal annoncé par le lecteur (bits/s ; null ou 0 = inconnu).</param>
    /// <param name="headroom">Marge exigée pour garder la lecture directe (borné entre 1 et 10).</param>
    public static bool PreferAdaptive(AdaptiveStream mode, long fileBitrate, long? playerMax, double headroom)
    {
        if (mode != AdaptiveStream.Auto)
        {
            return mode == AdaptiveStream.Always;
        }

        double h = double.IsFinite(headroom) ? Math.Clamp(headroom, 1, 10) : 2;
        return fileBitrate > 0 && playerMax is > 0 && playerMax.Value < fileBitrate * h;
    }

    /// <summary>
    /// Place disque que demande le flux adaptatif d'une lecture dans le dossier des transcodages (octets). Avec la vidéo
    /// copiée en tête, Jellyfin y écrit la vidéo d'origine. La suppression des segments n'efface que derrière la lecture ;
    /// devant, seule la limitation de l'encodage (qui s'applique aussi à une copie : TranscodeManager.EnableThrottling)
    /// retient ffmpeg. Les deux réglages : les segments gardés plus l'avance permise par la limitation, et une minute de
    /// marge. Sinon le remux file jusqu'à la fin : la taille du fichier.
    /// </summary>
    public static long DiskNeeded(long fileBytes, long fileBitrate, bool segmentDeletion, int keepSeconds, bool throttling, int throttleSeconds)
    {
        long window = fileBitrate / 8 * (Math.Max(0, keepSeconds) + Math.Max(0, throttleSeconds) + 60);
        if (segmentDeletion && throttling && window > 0)
        {
            return fileBytes > 0 ? Math.Min(fileBytes, window) : window;
        }

        return fileBytes > 0 ? fileBytes : fileBitrate / 8 * 3 * 3600;   // taille inconnue : un film de 3 h
    }

    /// <summary>
    /// Lectures simultanées en flux adaptatif que la place libre permet, pour un film de <paramref name="hours"/> heures à
    /// <paramref name="bitrate"/> bits/s (page : capacité).
    /// </summary>
    public static long Capacity(long freeBytes, long bitrate, double hours, bool segmentDeletion, int keepSeconds, bool throttling, int throttleSeconds)
    {
        long need = DiskNeeded((long)(bitrate / 8.0 * hours * 3600), bitrate, segmentDeletion, keepSeconds, throttling, throttleSeconds);
        return freeBytes <= 0 || need <= 0 ? 0 : freeBytes * 3 / 4 / need;
    }

    /// <summary>Assez de place libre pour le flux adaptatif (marge d'un tiers : d'autres lectures écrivent au même endroit).</summary>
    public static bool EnoughDisk(long freeBytes, long neededBytes) => freeBytes < 0 || neededBytes <= 0 || freeBytes >= neededBytes * 4 / 3;

    /// <summary>Liste d'applications saisie (une par ligne ou séparées par des virgules), nettoyée.</summary>
    public static List<string> ParseClients(string? text)
        => (text ?? string.Empty).Split(new[] { '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(50).ToList();
}
