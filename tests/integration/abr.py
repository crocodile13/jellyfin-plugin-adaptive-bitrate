"""Test d'intégration d'Adaptive Bitrate sur un vrai Jellyfin (Docker), lancé par .github/workflows/integration.yml.

    python abr.py media <dossier>     vidéo de test (1080p, 8 Mb/s, deux pistes audio, sous-titres) avec le ffmpeg de Jellyfin
    python abr.py run                 mise en place, vérifications par l'API, puis lecture dans un vrai navigateur

Rien de réel : un motif de test généré, un compte créé pour l'occasion (mot de passe aléatoire, jamais écrit), aucun
secret. Rapport : $ABR_OUT/report.md (résumé du job) et report.json ; code de sortie non nul au moindre problème.
"""
from __future__ import annotations

import http.client as http_client
import json
import os
import re
import secrets
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

BASE = os.environ.get("ABR_URL", "http://127.0.0.1:8096")
# débit limité sur l'interface réseau du conteneur de Jellyfin (tc, comme un vrai lien lent : le serveur est retenu en
# envoyant). Un relais applicatif (Toxiproxy) ou le bridage de Chrome laissent le serveur tout envoyer d'un coup dans les
# tampons du système : il ne voyait rien (mesuré : 1 Gb/s pendant la baisse)
OUT = Path(os.environ.get("ABR_OUT", "abr-out"))
PROBE = Path(os.environ.get("ABR_PROBE", "probe"))      # monté dans le conteneur en /probe (ffprobe de Jellyfin)
JF = os.environ.get("ABR_CONTAINER", "jf")
PLUGIN_ID = "3c8e5a71-2f4b-4d96-a1e0-7b9d64c2f815"
DEVICE = "abr-test-" + secrets.token_hex(4)
CLIENT = f'MediaBrowser Client="Adaptive Bitrate test", Device="CI", DeviceId="{DEVICE}", Version="1.0"'
TOKEN = ""
USER_ID = ""
problems: list[str] = []
report: dict = {}
ITEMS: dict = {}
SOURCE_BITRATE = 8_000_000
DURATION = 150


def log(*a):
    print(*a, flush=True)


class HttpError(Exception):
    def __init__(self, status, method, path, detail=""):
        super().__init__(f"HTTP {status} {method} {path} {detail}")
        self.status = status


def http(method: str, path: str, body=None, query: dict | None = None, raw=False, timeout=120):
    # segment dont l'envoi est coupé (le test passe d'une qualité à l'autre dans la même lecture : Jellyfin arrête
    # l'encodage précédent) : redemandé, comme le fait un lecteur
    for attempt in range(3):
        try:
            return _http(method, path, body, query, raw, timeout)
        except http_client.IncompleteRead:
            if attempt == 2 or method != "GET":
                raise
            time.sleep(1)


def _http(method: str, path: str, body=None, query: dict | None = None, raw=False, timeout=120):
    url = path if path.startswith("http") else BASE + path
    if query:
        url += ("&" if "?" in url else "?") + urllib.parse.urlencode({k: v for k, v in query.items() if v is not None})
    data = None if body is None else json.dumps(body).encode()
    auth = CLIENT + (f', Token="{TOKEN}"' if TOKEN else "")
    req = urllib.request.Request(url, data=data, method=method, headers={"Authorization": auth, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            content = r.read()
            if raw:
                return content
            return json.loads(content) if content and r.headers.get_content_type() == "application/json" else content.decode(errors="replace")
    except urllib.error.HTTPError as e:
        detail = e.read()[:200].decode(errors="replace")
        e.close()
        raise HttpError(e.code, method, path.split("?")[0], detail) from None


def wait(what, fn, timeout=300, every=3):
    end = time.time() + timeout
    while True:
        try:
            r = fn()
            if r:
                return r
        except (HttpError, urllib.error.URLError, ConnectionError, TimeoutError):
            pass
        if time.time() > end:
            raise RuntimeError("délai dépassé : " + what)
        time.sleep(every)


def check(ok: bool, text: str):
    if not ok:
        problems.append(text)
    log(("✔ " if ok else "✖ ") + text)
    return ok


# ------------------------------------------------------------------ vidéo de test

def media(folder: str):
    """1080p 24 images/s, 8 Mb/s, 150 s, image clé toutes les 2 s ; audio anglais et français (stéréo AAC) ; sous-titres SRT."""
    d = Path(folder) / "movies" / "Adaptive Test Pattern (2026)"
    d.mkdir(parents=True, exist_ok=True)
    img = os.environ.get("ABR_IMAGE", "jellyfin/jellyfin:12.4")
    subprocess.run(["docker", "run", "--rm", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-v", f"{d.resolve()}:/m", img,
                    "-loglevel", "error", "-f", "lavfi", "-i", f"testsrc2=size=1920x1080:rate=24:duration={DURATION}",
                    "-f", "lavfi", "-i", f"sine=frequency=440:sample_rate=48000:duration={DURATION}",
                    "-f", "lavfi", "-i", f"sine=frequency=660:sample_rate=48000:duration={DURATION}",
                    "-map", "0", "-map", "1", "-map", "2", "-c:v", "libx264", "-preset", "veryfast", "-b:v", "8M", "-maxrate", "8M",
                    "-bufsize", "16M", "-g", "48", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "128k", "-ac", "2",
                    "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fre",
                    "/m/Adaptive Test Pattern (2026).mkv"], check=True)
    lines = []
    for i in range(DURATION // 5):
        a, b = i * 5, i * 5 + 4
        lines.append(f"{i + 1}\n00:{a // 60:02d}:{a % 60:02d},000 --> 00:{b // 60:02d}:{b % 60:02d},000\nSubtitle line {i + 1}\n")
    (d / "Adaptive Test Pattern (2026).en.srt").write_text("\n".join(lines), encoding="utf-8")
    log("vidéo de test :", sorted(p.name for p in d.iterdir()))
    formats_media(folder, img, lines)


FORMATS = "Adaptive Test Formats (2026)"


def formats_media(folder: str, img: str, srt_lines: list[str]):
    """Seconde vidéo, pour les formats de son et de sous-titres : image au-dessus d'une bande noire (un pixel clair dans la
    bande = un sous-titre incrusté) ; son AC3 5.1 48 kHz (anglais, ré-encodé pour le navigateur) et AAC mono 44,1 kHz
    (français) ; sous-titres SRT (anglais) et ASS (français) dans le fichier, même minutage que la première vidéo."""
    d = Path(folder) / "movies" / FORMATS
    src = Path(folder) / "formats-src"
    d.mkdir(parents=True, exist_ok=True)
    src.mkdir(parents=True, exist_ok=True)
    (src / "en.srt").write_text("\n".join(srt_lines), encoding="utf-8")
    ass = ["[Script Info]", "ScriptType: v4.00+", "PlayResX: 1920", "PlayResY: 1080", "",
           "[V4+ Styles]",
           "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
           "Style: Default,Arial,64,&H00FFFFFF,&H00FFFFFF,&H00000000,&H00000000,-1,0,0,0,100,100,0,0,1,2,0,2,20,20,60,1", "",
           "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text"]
    for i in range(DURATION // 5):
        a, b = i * 5, i * 5 + 4
        ass.append(f"Dialogue: 0,0:{a // 60:02d}:{a % 60:02d}.00,0:{b // 60:02d}:{b % 60:02d}.00,Default,,0,0,0,,Ligne {i + 1}")
    (src / "fr.ass").write_text("\n".join(ass) + "\n", encoding="utf-8")
    subprocess.run(["docker", "run", "--rm", "--entrypoint", "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-v", f"{d.resolve()}:/m", "-v", f"{src.resolve()}:/s", img,
                    "-loglevel", "error", "-f", "lavfi", "-i", f"testsrc2=size=1920x864:rate=24:duration={DURATION}",
                    "-f", "lavfi", "-i", f"sine=frequency=440:sample_rate=48000:duration={DURATION}",
                    "-f", "lavfi", "-i", f"sine=frequency=550:sample_rate=44100:duration={DURATION}",
                    "-i", "/s/en.srt", "-i", "/s/fr.ass",
                    "-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
                    "-vf", "pad=1920:1080:0:0:black", "-c:v", "libx264", "-preset", "veryfast", "-b:v", "8M", "-maxrate", "8M",
                    "-bufsize", "16M", "-g", "48", "-pix_fmt", "yuv420p",
                    "-c:a:0", "ac3", "-b:a:0", "384k", "-ac:a:0", "6", "-c:a:1", "aac", "-b:a:1", "96k", "-ac:a:1", "1",
                    "-c:s:0", "srt", "-c:s:1", "ass",
                    "-metadata:s:a:0", "language=eng", "-metadata:s:a:1", "language=fre",
                    "-metadata:s:s:0", "language=eng", "-metadata:s:s:1", "language=fre",
                    f"/m/{FORMATS}.mkv"], check=True)
    log("vidéo des formats :", sorted(p.name for p in d.iterdir()))


# ------------------------------------------------------------------ mise en place

def setup():
    global TOKEN, USER_ID
    info = wait("démarrage de Jellyfin", lambda: (lambda i: i if isinstance(i, dict) and i.get("Version") else None)(http("GET", "/System/Info/Public")))
    report["jellyfin"] = info.get("Version")
    log("Jellyfin", info.get("Version"))
    password = secrets.token_urlsafe(24)   # jamais écrit
    if not info.get("StartupWizardCompleted"):
        http("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        http("GET", "/Startup/User")
        http("POST", "/Startup/User", {"Name": "admin", "Password": password})
        http("POST", "/Startup/RemoteAccess", {"EnableRemoteAccess": True})
        http("POST", "/Startup/Complete")
    auth = http("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": password})
    TOKEN, USER_ID = auth["AccessToken"], auth["User"]["Id"]
    print(f"::add-mask::{TOKEN}", flush=True)
    http("POST", "/Library/VirtualFolders", {"LibraryOptions": {"PathInfos": [{"Path": "/media/movies"}]}},
         {"name": "Movies", "collectionType": "movies", "refreshLibrary": "true"})
    def first_movie():
        items = (http("GET", "/Items", query={"IncludeItemTypes": "Movie", "Recursive": "true", "userId": USER_ID}) or {}).get("Items") or []
        by = {i.get("Name", ""): i for i in items}
        main = next((i for n, i in by.items() if n.startswith("Adaptive Test Pattern")), None)
        fmt = next((i for n, i in by.items() if n.startswith("Adaptive Test Formats")), None)
        if main and fmt:
            ITEMS["formats"] = fmt
            return main
        return None   # bibliothèque encore incomplète pendant l'analyse : nouvel essai
    try:
        item = wait("analyse de la bibliothèque", first_movie, timeout=120, every=5)
    except RuntimeError:
        # analyse lancée avec la création de la bibliothèque, parfois perdue au démarrage (12.4) : relancée
        log("bibliothèque toujours vide après 2 minutes : nouvelle analyse")
        http("POST", "/Library/Refresh")
        item = wait("analyse de la bibliothèque", first_movie, timeout=600, every=5)
    plugins = http("GET", "/Plugins")
    check(any(p.get("Id", "").replace("-", "") == PLUGIN_ID.replace("-", "") and p.get("Status") == "Active" for p in plugins),
          "plugin chargé et actif : " + ", ".join(f"{p['Name']} {p['Version']} ({p.get('Status')})" for p in plugins))
    return item


def configure(**values):
    cfg = http("GET", f"/Plugins/{PLUGIN_ID}/Configuration")
    cfg.update(values)
    http("POST", f"/Plugins/{PLUGIN_ID}/Configuration", cfg)


PROFILE = {
    "MaxStreamingBitrate": 120_000_000,
    "DirectPlayProfiles": [{"Container": "mp4,mkv", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac"}],
    "TranscodingProfiles": [{"Container": "ts", "Type": "Video", "VideoCodec": "h264", "AudioCodec": "aac", "Protocol": "hls",
                             "Context": "Streaming", "MaxAudioChannels": "2", "MinSegments": 1, "BreakOnNonKeyFrames": True}],
    "SubtitleProfiles": [{"Format": "vtt", "Method": "Hls"}, {"Format": "srt", "Method": "External"}],
    "CodecProfiles": [], "ContainerProfiles": [],
}


def playback(item, bitrate, audio=None, subtitle=None, profile=None, direct=True):
    body = {"UserId": USER_ID, "DeviceProfile": profile or PROFILE, "MaxStreamingBitrate": bitrate, "AutoOpenLiveStream": True,
            "EnableDirectPlay": direct, "EnableDirectStream": True, "EnableTranscoding": True, "AllowVideoStreamCopy": True, "AllowAudioStreamCopy": True}
    if audio is not None:
        body["AudioStreamIndex"] = audio
    if subtitle is not None:
        body["SubtitleStreamIndex"] = subtitle
    return http("POST", f"/Items/{item['Id']}/PlaybackInfo", body, {"userId": USER_ID})


def master(info):
    src = info["MediaSources"][0]
    url = src.get("TranscodingUrl")
    if not url:
        return src, None, None
    return src, BASE + url, http("GET", BASE + url)


def variants(playlist: str):
    lines = [l.strip() for l in playlist.splitlines()]
    out = []
    for i, l in enumerate(lines):
        if l.startswith("#EXT-X-STREAM-INF:"):
            uri = next((x for x in lines[i + 1:] if x and not x.startswith("#")), "")
            attr = dict((m.group(1), m.group(2).strip('"')) for m in re.finditer(r'([A-Z-]+)=("[^"]*"|[^,]*)', l.split(":", 1)[1]))
            out.append({"bandwidth": int(attr.get("BANDWIDTH", 0)), "resolution": attr.get("RESOLUTION", ""), "uri": uri,
                        "query": {k.lower(): v for k, v in urllib.parse.parse_qsl(urllib.parse.urlparse(uri).query)}})
    return out


def height(v):
    return int(v["resolution"].split("x")[1]) if "x" in v["resolution"] else 0


# ------------------------------------------------------------------ vérifications par l'API

def api_checks(item):
    # pistes : connues une fois le fichier analysé (peu après son apparition dans la bibliothèque)
    streams = wait("analyse des pistes de la vidéo", lambda: (lambda m: m if sum(1 for s in m if s["Type"] == "Audio") >= 2 else None)(
        http("GET", f"/Items/{item['Id']}", query={"userId": USER_ID}).get("MediaStreams") or []), timeout=180)
    audio = [s["Index"] for s in streams if s["Type"] == "Audio"]
    subs = [s["Index"] for s in streams if s["Type"] == "Subtitle"]
    check(len(audio) == 2 and len(subs) >= 1, f"vidéo de test : pistes audio {audio}, sous-titres {subs}")
    a2, s1 = audio[-1], subs[0]

    # 1. transcodage (6 Mb/s demandés sur un fichier à 8 Mb/s) : échelle complète sous la qualité de départ
    # protection du serveur coupée pour tout le reste du test : les lectures précédentes, jamais arrêtées, encodent encore et
    # atteignent vite le plafond automatique de la machine de test (4 cœurs : 2 encodages) ; elle a sa propre vérification
    configure(Enabled=True, Scope="All", MaxRungs=4, Step=0.6, MinBitrateKbps=700, RungsAbove=0, AdaptiveStream="Off", Protection=False)
    src, murl, text = master(playback(item, 6_000_000, audio=a2, subtitle=s1))
    check(text is not None, "transcodage : une playlist HLS maîtresse")
    v = variants(text or "")
    report["ladder_transcode"] = [(x["bandwidth"], x["resolution"], x["query"].get("videobitrate")) for x in v]
    check(len(v) >= 4, f"transcodage : {len(v)} qualités ({[x['resolution'] for x in v]})")
    check(all(a["bandwidth"] > b["bandwidth"] for a, b in zip(v, v[1:])), "transcodage : débits décroissants")
    check(all(height(a) >= height(b) for a, b in zip(v, v[1:])) and height(v[-1]) < height(v[0]), "transcodage : images de plus en plus petites")
    top = v[0]["query"] if v else {}
    for x in v[1:]:
        q = x["query"]
        same = all(q.get(k) == top.get(k) for k in ("playsessionid", "deviceid", "audiostreamindex", "subtitlestreamindex", "mediasourceid", "segmentcontainer"))
        if not check(same and q.get("allowvideostreamcopy") == "false", f"marche {q.get('videobitrate')} : même session, piste audio, sous-titres, conteneur ; vidéo jamais copiée"):
            break
    report["top_query"] = {k: v for k, v in top.items() if k not in ("api_key", "apikey", "deviceid", "playsessionid", "tag")}
    check(len(set(x["query"].get("audiostreamindex") for x in v)) == 1, "même piste audio dans toutes les qualités")

    # 2. segments : mêmes durées dans toutes les qualités, et passage d'une qualité à l'autre sans trou ni chevauchement
    base = murl.split("/master.m3u8")[0] + "/"
    lists = {}
    for x in (v[0], v[-1]):
        lists[x["uri"]] = http("GET", base + x["uri"])
    durs = [re.findall(r"#EXTINF:([\d.]+)", t) for t in lists.values()]
    check(len(durs[0]) > 10 and durs[0] == durs[1], f"segments : {len(durs[0])} et {len(durs[1])}, mêmes durées dans les deux qualités")
    segs = [[l for l in t.splitlines() if l and not l.startswith("#")] for t in lists.values()]
    switch(base, segs[0], segs[1], 5)
    switch(base, segs[1], segs[0], 9)

    # 3. sous-titres incrustés : chaque qualité les incruste aussi
    burn = dict(PROFILE, SubtitleProfiles=[{"Format": "srt", "Method": "Encode"}])
    _, _, text = master(playback(item, 6_000_000, audio=a2, subtitle=s1, profile=burn))
    vb = variants(text or "")
    check(len(vb) >= 3 and all(x["query"].get("subtitlemethod", "").lower() == "encode" and x["query"].get("subtitlestreamindex") == str(s1) for x in vb),
          f"sous-titres incrustés : {len(vb)} qualités, toutes avec SubtitleMethod=Encode et la piste {s1}")

    # 4. plugin coupé, ou lecteur local avec « hors du réseau local » : la playlist de Jellyfin telle quelle
    configure(Enabled=False)
    _, _, text = master(playback(item, 6_000_000))
    check(len(variants(text or "")) == 1, "plugin coupé : une seule qualité (playlist de Jellyfin)")
    configure(Enabled=True, Scope="Remote")
    _, _, text = master(playback(item, 6_000_000))
    check(len(variants(text or "")) == 1, "lecteur local, réglage « hors du réseau local » : une seule qualité")

    # 5. flux adaptatif plutôt que lecture directe : vidéo copiée en tête, transcodages dessous
    configure(Enabled=True, Scope="All", AdaptiveStream="Off")
    src, _, _ = master(playback(item, 100_000_000))
    check(src.get("SupportsDirectPlay") is True, "option coupée : lecture directe possible")
    # automatique : lecture directe quand le lecteur annonce au moins deux fois le débit du fichier (8 Mb/s), flux
    # adaptatif sinon (débit annoncé lu dans le corps de la demande, comme le fait jellyfin-web)
    configure(AdaptiveStream="Auto", DirectHeadroom=2)
    src, _, _ = master(playback(item, 100_000_000))
    check(src.get("SupportsDirectPlay") is True, "automatique, 100 Mb/s annoncés pour un fichier à 8 Mb/s : lecture directe")
    src, _, text = master(playback(item, 12_000_000))
    check(src.get("SupportsDirectPlay") is False and text is not None and len(variants(text)) >= 3,
          f"automatique, 12 Mb/s annoncés : flux adaptatif ({len(variants(text or ''))} qualités)")
    st = (http("GET", "/AdaptiveBitrate/Status", query={"lang": "fr"}).get("encoding") or {})
    report["encoding"] = st
    check(isinstance(st.get("transcodeFreeMb"), int) and st.get("capacity"), f"état : place des transcodages et lectures simultanées possibles ({st.get('transcodeFreeMb')} Mo, {st.get('capacity')})")
    configure(AdaptiveStream="Always")
    src, murl, text = master(playback(item, 100_000_000))
    v = variants(text or "")
    report["ladder_remux"] = [(x["bandwidth"], x["resolution"], x["query"].get("videobitrate")) for x in v]
    check(src.get("SupportsDirectPlay") is False and text is not None, "option active : pas de lecture directe, flux HLS")
    check(len(v) >= 4 and v[0]["query"].get("allowvideostreamcopy") != "false", f"option active : vidéo copiée en tête, {len(v) - 1} qualités transcodées dessous")
    check(all(a["bandwidth"] > b["bandwidth"] for a, b in zip(v, v[1:])) and len(v) >= 2 and height(v[-1]) < height(v[0]),
          f"option active : qualités plus basses que le fichier, débits et images décroissants ({[(x['bandwidth'] // 1000, x['resolution']) for x in v]})")
    if len(v) >= 2:
        base = murl.split("/master.m3u8")[0] + "/"
        a, b = http("GET", base + v[0]["uri"]), http("GET", base + v[-1]["uri"])
        sa, sb = [[l for l in t.splitlines() if l and not l.startswith("#")] for t in (a, b)]
        switch(base, sa, sb, 6, tolerance=0.6, same_cut=False)   # copie : segments coupés aux images clés de la source
        # l'autre qualité dans une autre lecture : dans la même, Jellyfin sert tel quel un segment déjà sur le disque (ses
        # fichiers sont nommés par lecture, pas par qualité), ici celui de la copie demandé juste avant
        _, murl2, text2 = master(playback(item, 100_000_000))
        v2 = variants(text2 or "")
        if check(len(v2) == len(v), f"seconde lecture : mêmes qualités ({len(v2)})"):
            base2 = murl2.split("/master.m3u8")[0] + "/"
            timeline(base, a, base2, http("GET", base2 + v2[-1]["uri"]), 6, "vidéo copiée en tête")

    status = http("GET", "/AdaptiveBitrate/Status", query={"lang": "fr"})
    check(bool(status.get("sessions")) and status.get("compatible") is True, f"page de configuration : {len(status.get('sessions') or [])} lectures listées, compatible")


def offset(base, playlist: str, k: int, name: str) -> float | None:
    """Décalage entre les horodatages d'une qualité et le temps de la vidéo : premier horodatage du segment k moins la
    durée des segments qui le précèdent (EXTINF)."""
    durs = [float(x) for x in re.findall(r"#EXTINF:([\d.]+)", playlist)]
    segs = [l for l in playlist.splitlines() if l and not l.startswith("#")]
    f = PROBE / name
    f.write_bytes(http("GET", base + segs[k], raw=True, timeout=300))
    v = first_pts(probe(f), "video")
    return None if v is None else v - sum(durs[:k])


def frames(path: Path) -> dict:
    """Images d'un segment, réduites à 32×18 en gris : {horodatage arrondi à 1 ms : octets}."""
    r = subprocess.run(["docker", "exec", JF, "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-hide_banner", "-copyts", "-i", "/probe/" + path.name, "-an",
                        "-vf", "scale=32:18,format=gray,showinfo", "-f", "rawvideo", "-"], capture_output=True)
    pts = [float(m.group(1)) for m in re.finditer(rb"\[Parsed_showinfo[^\]]*\] n:\s*\d+ pts:\s*\S+\s+pts_time:([\d.]+)", r.stderr)]
    raw = r.stdout
    return {round(t, 3): raw[i * 576:(i + 1) * 576] for i, t in enumerate(pts) if len(raw) >= (i + 1) * 576}


def timeline(base, pa: str, base_b, pb: str, k: int, what: str):
    """Deux qualités sur la même ligne de temps : à un même horodatage, la même image (le motif change à chaque image ;
    un décalage d'une image se verrait). Le lecteur place images, son et sous-titres sur ces horodatages."""
    sa = [l for l in pa.splitlines() if l and not l.startswith("#")]
    sb = [l for l in pb.splitlines() if l and not l.startswith("#")]
    fa, fb = PROBE / f"ta{k}.ts", PROBE / f"tb{k}.ts"
    fa.write_bytes(http("GET", base + sa[k], raw=True, timeout=300))
    ia = frames(fa)
    if not ia:
        check(False, f"{what} : images du segment {k} illisibles")
        return
    # segment de l'autre qualité qui contient ces horodatages (coupes différentes : copie aux images clés du fichier)
    lo, hi = min(ia), max(ia)
    ib, seen = {}, []
    # l'autre qualité n'a pas forcément la même durée de segment (relevé : 6 s en copie, 3 s transcodé) : le segment
    # qui couvre ces instants se trouve par le temps, pas par le numéro
    def fetch(j):
        fb.write_bytes(http("GET", base_b + sb[j], raw=True, timeout=300))
        got = frames(fb)
        seen.append((j, len(got), round(min(got), 2) if got else None, round(max(got), 2) if got else None))
        return got
    probe_ = fetch(min(k, len(sb) - 1))
    if probe_:
        dur = max(probe_) - min(probe_) + 1 / 24
        j0 = min(k, len(sb) - 1) + int((lo - min(probe_)) // dur)
        for j in range(max(0, j0 - 1), min(len(sb), j0 + int((hi - lo) // dur) + 3)):
            got = fetch(j)
            if got and min(got) <= hi and max(got) >= lo:
                ib.update(got)
    report.setdefault("timeline", []).append({"what": what, "a": (k, len(ia), lo, hi), "b": seen})
    times = sorted(ib)
    nearest = lambda t: min(times, key=lambda u: abs(u - t)) if times else None
    common = [t for t in sorted(ia) if times and abs(nearest(t) - t) <= 0.021]   # à une demi-image près (24 images/s)
    if not check(len(common) >= 10, f"{what} : {len(common)} images aux mêmes horodatages dans les deux qualités (segment {k} : {len(ia)} images de {lo} à {hi} s ; autre qualité : {seen})"):
        return
    diff = lambda x, y: sum(abs(p - q) for p, q in zip(x, y)) / len(x)
    # pour chaque image, l'image de l'autre qualité qui lui ressemble le plus : décalage en images
    shifts = []
    for t in common[::max(1, len(common) // 12)]:
        i = times.index(nearest(t))
        near = times[max(0, i - 12):i + 13]
        best = min(near, key=lambda u: diff(ia[t], ib[u]))
        shifts.append(round((best - nearest(t)) * 24))
    ok = sum(1 for x in shifts if x == 0) >= len(shifts) * 0.8
    check(ok, f"{what} : même image au même horodatage que les qualités transcodées (décalages en images : {shifts})")


def burned(base, playlist: str, name: str, what: str):
    """Sous-titre incrusté : dans la bande noire sous l'image, la ligne 7 (30 à 34 s) disparaît à 34 s et la ligne 8
    revient à 35 s. Instants des changements, en temps de la vidéo (segment contenant 34 et 35 s)."""
    durs = [float(x) for x in re.findall(r"#EXTINF:([\d.]+)", playlist)]
    segs = [l for l in playlist.splitlines() if l and not l.startswith("#")]
    k = next(i for i in range(len(durs)) if sum(durs[:i + 1]) > 35.5 or i == len(durs) - 1)
    k0 = next(i for i in range(len(durs)) if sum(durs[:i + 1]) > 33.5)
    frames = []
    for i in range(k0, k + 1):
        f = PROBE / f"{name}{i}.ts"
        f.write_bytes(http("GET", base + segs[i], raw=True, timeout=300))
        first = first_pts(probe(f), "video")
        r = subprocess.run(["docker", "exec", JF, "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-hide_banner", "-copyts", "-i", "/probe/" + f.name, "-an",
                            "-vf", "crop=iw:ih*0.16:0:ih*0.83,format=gray,blackframe=amount=99:threshold=40,showinfo", "-f", "null", "-"],
                           capture_output=True, text=True)
        black = {int(m.group(1)) for m in re.finditer(r"\[Parsed_blackframe[^\]]*\] frame:(\d+)", r.stderr)}
        for m in re.finditer(r"\[Parsed_showinfo[^\]]*\] n:\s*(\d+) pts:\s*\S+\s+pts_time:([\d.]+)", r.stderr):
            if first is not None:
                frames.append((sum(durs[:i]) + float(m.group(2)) - first, int(m.group(1)) not in black))
    frames.sort()
    off = next((t for (t, a), (_, b) in zip(frames, frames[1:]) if a and not b and t > 33), None)
    on = next((t for (t, a), (_, b) in zip(frames, frames[1:]) if not a and b and t > 34.2), None)
    ok = off is not None and on is not None and abs(off - 34) <= 0.15 and abs(on - 35) <= 0.15
    shown = sum(1 for _, x in frames if x)
    span = (round(frames[0][0], 2), round(frames[-1][0], 2)) if frames else None
    check(ok, f"{what} : sous-titre incrusté qui disparaît à {off if off is None else round(off, 2)} s (34) et revient à {on if on is None else round(on, 2)} s (35) ({len(frames)} images de {span}, {shown} avec du texte)")
    return off, on


def hls_subtitles(base, master_text: str, pa: str, pb: str, what: str):
    """Sous-titres livrés en HLS (WebVTT) : leur ligne de temps (X-TIMESTAMP-MAP) est celle de chaque qualité."""
    m = re.search(r'#EXT-X-MEDIA:TYPE=SUBTITLES[^\n]*URI="([^"]+)"', master_text)
    if not check(m is not None, f"{what} : piste de sous-titres HLS dans la playlist"):
        return
    sub_url = urllib.parse.urljoin(base, m.group(1))
    sub_list = http("GET", sub_url)
    first = next(l for l in sub_list.splitlines() if l and not l.startswith("#"))
    try:
        vtt = http("GET", urllib.parse.urljoin(sub_url, first), raw=True).decode("utf-8", "replace")
    except HttpError as e:
        check(False, f"{what} : segment de sous-titres refusé par Jellyfin ({e.status})")
        return
    tm = re.search(r"X-TIMESTAMP-MAP=([^\n]+)", vtt)
    mpegts = re.search(r"MPEGTS:(\d+)", tm.group(1)) if tm else None
    local = re.search(r"LOCAL:(\d+):(\d+):([\d.]+)", tm.group(1)) if tm else None
    sub_off = None if not mpegts else int(mpegts.group(1)) / 90000 - (int(local.group(1)) * 3600 + int(local.group(2)) * 60 + float(local.group(3)) if local else 0)
    # chaque ligne « Subtitle line N » commence à (N - 1) × 5 s du temps de la vidéo
    cues = [(sum(float(x) * 60 ** i for i, x in enumerate(reversed(m.group(1).split(":")))), int(m.group(2)))
            for m in re.finditer(r"([\d:.]+) --> [^\n]*\n(?:[^\n]+\n)*?[^\n]*Subtitle line (\d+)", vtt)]
    cue_ok = bool(cues) and all(abs(t - (n - 1) * 5) <= 0.05 for t, n in cues)
    oa, ob = offset(base, pa, 0, "sa0.ts"), offset(base, pb, 0, "sb0.ts")
    da = None if sub_off is None or oa is None else abs(sub_off - oa)
    db = None if sub_off is None or ob is None else abs(sub_off - ob)
    check(da is not None and db is not None and da <= 0.1 and db <= 0.1 and cue_ok,
          f"{what} : sous-titres HLS sur la ligne de temps des deux qualités (écarts {da if da is None else round(da * 1000)} et {db if db is None else round(db * 1000)} ms ; {len(cues)} lignes à leur place : {cue_ok})")


def guard_checks(item):
    """Protection du serveur : des encodages vidéo en cours (n) ; plafond de n, une nouvelle lecture reçoit la playlist de
    Jellyfin telle quelle ; plafond de n + 1, une échelle courte (celle de Jellyfin et la plus basse) ; protection coupée,
    l'échelle complète."""
    # au repos, plafond large : les lectures précédentes encodent encore (voir setup)
    configure(Enabled=True, Scope="All", AdaptiveStream="Off", MaxRungs=4, Protection=True, GuardEncodes=True, GuardReduce=True, MaxEncodes=64)
    _, murl, text = master(playback(item, 6_000_000))
    v = variants(text or "")
    if not check(len(v) >= 3, f"protection : échelle complète au repos ({len(v)} qualités)"):
        return
    base = murl.split("/master.m3u8")[0] + "/"
    low = [l for l in http("GET", base + v[-1]["uri"]).splitlines() if l and not l.startswith("#")]
    http("GET", base + low[0], raw=True, timeout=300)   # démarre l'encodage de la qualité la plus basse
    state = lambda: (http("GET", "/AdaptiveBitrate/Status", query={"lang": "fr"}).get("guard") or {})
    try:
        seen = wait("encodage vidéo vu par la protection", lambda: state() if (state().get("encodes") or 0) >= 1 else None, timeout=60, every=1)
    except RuntimeError:
        seen = state()
    report["guard"] = {"repos": seen}
    if not check((seen.get("encodes") or 0) >= 1, f"protection : l'encodage en cours est compté ({seen})"):
        return
    # plafond à hauteur des encodages en cours (le nôtre et ceux des lectures précédentes)
    n = seen.get("encodes") or 1
    configure(MaxEncodes=n)
    _, _, t1 = master(playback(item, 6_000_000))
    g1 = state()
    report["guard"]["plafond 1"] = g1
    check(len(variants(t1 or "")) == 1, f"protection, plafond de {n} atteint : la playlist de Jellyfin telle quelle ({len(variants(t1 or ''))} qualités)")
    check("plafond" in ((g1.get("lastLimit") or {}).get("reason") or ""), f"protection : la page dit pourquoi ({g1.get('lastLimit')})")
    configure(MaxEncodes=n + 1)
    _, _, t2 = master(playback(item, 6_000_000))
    v2 = variants(t2 or "")
    check(len(v2) == 2 and v2[-1]["bandwidth"] == v[-1]["bandwidth"], f"protection, une place sous le plafond : deux qualités, celle de Jellyfin et la plus basse ({[x['bandwidth'] for x in v2]})")
    configure(Protection=False)
    _, _, t3 = master(playback(item, 6_000_000))
    check(len(variants(t3 or "")) == len(v), f"protection coupée : l'échelle complète ({len(variants(t3 or ''))} qualités)")
    configure(Protection=False, MaxEncodes=0)


def formats_checks(item):
    """Formats de son et de sous-titres : son ré-encodé (AC3 5.1) ou copié (AAC mono 44,1 kHz), sous-titres du fichier
    livrés en HLS ou incrustés (SRT, ASS) : rien ne se décale ni ne coupe d'une qualité à l'autre."""
    streams = wait("analyse des pistes de la vidéo des formats", lambda: (lambda m: m if sum(1 for x in m if x["Type"] == "Subtitle") >= 2 else None)(
        http("GET", f"/Items/{item['Id']}", query={"userId": USER_ID}).get("MediaStreams") or []), timeout=180)
    audio = {x.get("Codec", "").lower(): x["Index"] for x in streams if x["Type"] == "Audio"}
    subs = {x.get("Codec", "").lower(): x["Index"] for x in streams if x["Type"] == "Subtitle"}
    report["formats_streams"] = {"audio": audio, "subtitles": subs}
    check("ac3" in audio and "aac" in audio and any(c in subs for c in ("srt", "subrip")) and any(c in subs for c in ("ass", "ssa")),
          f"vidéo des formats : son {sorted(audio)}, sous-titres {sorted(subs)}")
    srt = subs.get("subrip", subs.get("srt"))
    ass = subs.get("ass", subs.get("ssa"))
    configure(Enabled=True, Scope="All", MaxRungs=4, Step=0.5, MinBitrateKbps=700, RungsAbove=0, AdaptiveStream="Off")
    hls_profile = dict(PROFILE, SubtitleProfiles=[{"Format": "vtt", "Method": "Hls"}])
    for codec, what in (("ac3", "son AC3 5.1 ré-encodé"), ("aac", "son AAC mono 44,1 kHz copié")):
        if codec not in audio or srt is None:
            continue
        _, murl, text = master(playback(item, 6_000_000, audio=audio[codec], subtitle=srt, profile=hls_profile))
        v = variants(text or "")
        if not check(len(v) >= 3, f"{what} : {len(v)} qualités"):
            continue
        base = murl.split("/master.m3u8")[0] + "/"
        pa, pb = http("GET", base + v[0]["uri"]), http("GET", base + v[-1]["uri"])
        sa, sb = [[l for l in t.splitlines() if l and not l.startswith("#")] for t in (pa, pb)]
        switch(base, sa, sb, 5, tag=f"{what}, ")
        switch(base, sb, sa, 9, tag=f"{what}, ")
        hls_subtitles(base, text, pa, pb, f"{what}, sous-titres SRT du fichier")
    for sub, what in ((srt, "SRT du fichier incrusté"), (ass, "ASS du fichier incrusté")):
        if sub is None or "ac3" not in audio:
            continue
        burn = dict(PROFILE, SubtitleProfiles=[{"Format": "srt", "Method": "Encode"}, {"Format": "subrip", "Method": "Encode"},
                                               {"Format": "ass", "Method": "Encode"}, {"Format": "ssa", "Method": "Encode"}])
        _, murl, text = master(playback(item, 6_000_000, audio=audio["ac3"], subtitle=sub, profile=burn))
        v = variants(text or "")
        if not check(len(v) >= 3, f"{what} : {len(v)} qualités"):
            continue
        base = murl.split("/master.m3u8")[0] + "/"
        times = []
        for x, n in ((v[0], "hi"), (v[-1], "lo")):
            times.append(burned(base, http("GET", base + x["uri"]), f"{n}{sub}-", f"{what}, qualité {x['resolution']}"))
        report.setdefault("burned", []).append({"what": what, "times": times})


def probe(path: Path) -> dict:
    r = subprocess.run(["docker", "exec", JF, "/usr/lib/jellyfin-ffmpeg/ffprobe", "-v", "error", "-show_streams", "-show_format",
                        "-show_entries", "packet=stream_index,pts_time,duration_time,flags", "-of", "json", "/probe/" + path.name],
                       capture_output=True, text=True)
    return json.loads(r.stdout or "{}")


def first_pts(pr, kind):
    i = next((x["index"] for x in pr.get("streams", []) if x.get("codec_type") == kind), None)
    ts = [float(p["pts_time"]) for p in pr.get("packets") or [] if p.get("stream_index") == i and p.get("pts_time") not in (None, "N/A")]
    return min(ts) if ts else None


def switch(base, from_segs, to_segs, k, tolerance=0.15, tag="", same_cut=True):
    """Segment k d'une qualité puis k+1 d'une autre (un changement de qualité) : la suite commence où le premier finit. Puis
    le segment k+1 de l'ancienne qualité : image et son aux mêmes horodatages dans les deux (sinon les sous-titres, placés
    par le lecteur sur le temps de la vidéo, et le son se décaleraient après un changement)."""
    PROBE.mkdir(exist_ok=True)
    a, b = PROBE / f"a{k}.ts", PROBE / f"b{k + 1}.ts"
    a.write_bytes(http("GET", base + from_segs[k], raw=True, timeout=300))
    b.write_bytes(http("GET", base + to_segs[k + 1], raw=True, timeout=300))
    pa, pb = probe(a), probe(b)
    fa, fb = pa.get("format", {}), pb.get("format", {})
    end_a = float(fa.get("start_time", 0)) + float(fa.get("duration", 0))
    start_b = float(fb.get("start_time", 0))
    va = [s for s in pb.get("streams", []) if s.get("codec_type") == "video"]
    aa = [(s.get("codec_name"), s.get("channels"), s.get("sample_rate")) for s in pa.get("streams", []) if s.get("codec_type") == "audio"]
    ab = [(s.get("codec_name"), s.get("channels"), s.get("sample_rate")) for s in pb.get("streams", []) if s.get("codec_type") == "audio"]
    def stream(pr, kind):
        return next((x["index"] for x in pr.get("streams", []) if x.get("codec_type") == kind), None)

    def packets(pr, kind):
        i = stream(pr, kind)
        return [p for p in pr.get("packets") or [] if p.get("stream_index") == i and p.get("pts_time") not in (None, "N/A")]
    vb = packets(pb, "video")
    key = bool(vb) and "K" in (min(vb, key=lambda p: float(p["pts_time"])).get("flags") or "")

    # son continu au changement : le son du nouveau segment commence là où finit celui de l'ancien (les lecteurs placent
    # image et son par leurs horodatages, ceux du fichier d'origine dans toutes les qualités : un trou s'entendrait, un
    # chevauchement est absorbé)
    def audio_span(pr):
        ps = packets(pr, "audio")
        if not ps:
            return None
        ends = [float(p["pts_time"]) + float(p.get("duration_time") or 0) for p in ps]
        return min(float(p["pts_time"]) for p in ps), max(ends)
    sa, sb = audio_span(pa), audio_span(pb)
    gap = None if not (sa and sb) else sb[0] - sa[1]
    report.setdefault("switches", []).append({"k": k, "end_a": round(end_a, 3), "start_b": round(start_b, 3), "audio_a": aa, "audio_b": ab})
    check(abs(start_b - end_a) <= tolerance, f"{tag}changement de qualité au segment {k + 1} : fin {end_a:.3f} s, suite à {start_b:.3f} s")
    check(bool(va) and key, f"{tag}segment {k + 1} de la nouvelle qualité : commence par une image clé")
    check(aa == ab and bool(aa), f"{tag}segment {k + 1} : même audio des deux côtés {aa}")
    if same_cut:
        c = PROBE / f"c{k + 1}.ts"
        c.write_bytes(http("GET", base + from_segs[k + 1], raw=True, timeout=300))
        pc = probe(c)
        dv = None if first_pts(pb, "video") is None or first_pts(pc, "video") is None else abs(first_pts(pb, "video") - first_pts(pc, "video"))
        da = None if first_pts(pb, "audio") is None or first_pts(pc, "audio") is None else abs(first_pts(pb, "audio") - first_pts(pc, "audio"))
        check(dv is not None and dv <= 0.01 and da is not None and da <= 0.03,
              f"{tag}segment {k + 1} dans les deux qualités : mêmes horodatages (image {dv if dv is None else round(dv * 1000)} ms, son {da if da is None else round(da * 1000)} ms d'écart)")
    check(gap is not None and gap <= 0.05,
          f"{tag}segment {k + 1} : son continu au changement de qualité (écart {gap if gap is None else round(gap * 1000)} ms : négatif = chevauchement)")


# ------------------------------------------------------------------ lecture dans un vrai navigateur

VIDEO_JS = """() => { const v = document.querySelector('video'); if (!v) return null;
  const subEl = document.querySelector('.videoSubtitlesInner, .videoSubtitles');
  let sub = subEl ? subEl.textContent.trim() : '';
  if (!sub) { for (const tt of v.textTracks || []) { if (tt.mode === 'showing' && tt.activeCues && tt.activeCues.length) { sub = tt.activeCues[0].text; } } }
  return { t: v.currentTime, err: v.error ? v.error.code : 0, sub, paused: v.paused, ready: v.readyState, ended: v.ended,
           buf: v.buffered.length ? v.buffered.end(v.buffered.length - 1) - v.currentTime : 0,
           hole: (() => { let h = 0; for (let i = 0; i + 1 < v.buffered.length; i++) { if (v.buffered.end(i) > v.currentTime - 0.1) { h = Math.max(h, v.buffered.start(i + 1) - v.buffered.end(i)); } } return h; })(),
           audio: v.webkitAudioDecodedByteCount || 0, frames: v.getVideoPlaybackQuality ? v.getVideoPlaybackQuality().totalVideoFrames : 0 }; }"""


# profils de réseau : (début, fin, kb/s) ; hors des plages, réseau libre
DROP = [(30, 90, 1600)]                                   # une baisse d'une minute
YOYO = [(25, 45, 1600), (60, 80, 1600)]                   # un réseau qui fait le yoyo


def link(kbps):
    """Débit sortant du conteneur de Jellyfin : kb/s, ou -1 pour le réseau libre (tc dans son espace réseau)."""
    pid = subprocess.run(["docker", "inspect", "-f", "{{.State.Pid}}", JF], capture_output=True, text=True).stdout.strip()
    tc = ["sudo", "nsenter", "-t", pid, "-n", "tc", "qdisc"]
    subprocess.run(tc + ["del", "dev", "eth0", "root"], capture_output=True)
    if kbps > 0:
        subprocess.run(tc + ["add", "dev", "eth0", "root", "tbf", "rate", f"{kbps}kbit", "burst", "32kbit", "latency", "300ms"], check=True)


def clean(text: str) -> str:
    """Texte affiché sans les marques invisibles (jellyfin-web ajoute une marque de sens d'écriture, U+200E)."""
    return re.sub(r"[\u200e\u200f\u202a-\u202e\u2066-\u2069]", "", text or "").strip()


def browser_run(item, label: str, profile=None, length=130, shaped=False):
    """Lecture de `length` s sous un profil de réseau (par défaut une baisse à 1,6 Mb/s de 30 à 90 s). Coupures, qualités,
    redémarrages. shaped : le débit est limité sur l'interface de Jellyfin (tc), sinon par Chrome (après réception) ;
    avec tc, la mesure du serveur est relevée toutes les 2 s."""
    profile = profile or DROP
    base = BASE
    from playwright.sync_api import sync_playwright
    info = http("GET", "/System/Info/Public")
    creds = {"Servers": [{"Id": info["Id"], "ManualAddress": base, "LocalAddress": base, "UserId": USER_ID, "AccessToken": TOKEN,
                          "LastConnectionMode": 2, "DateLastAccessed": int(time.time() * 1000)}]}
    res = {"label": label, "variants": [], "playbackinfo": 0, "stall_s": 0.0, "stalls": 0, "errors": []}
    measuring = [False]
    with sync_playwright() as p:
        b = p.chromium.launch(channel="chrome", args=["--autoplay-policy=no-user-gesture-required"])
        ctx = b.new_context(viewport={"width": 1280, "height": 720})
        ctx.add_init_script("localStorage.setItem('jellyfin_credentials', %s);" % json.dumps(json.dumps(creds)))
        page = ctx.new_page()
        page.on("pageerror", lambda e: res["errors"].append(str(e)[:200]))

        def on_request(r):
            u = r.url
            if "/PlaybackInfo" in u and r.method == "POST" and measuring[0]:
                res["playbackinfo"] += 1   # une nouvelle demande de lecture en cours de route = la lecture a redémarré
            if "/main.m3u8" in u:
                q = {k.lower(): v for k, v in urllib.parse.parse_qsl(urllib.parse.urlparse(u).query)}
                res["variants"].append((round(time.time() - start, 1), q.get("videobitrate", "copie")))
        start = time.time()
        page.on("request", on_request)
        page.goto(f"{base}/web/#/details?id={item['Id']}", wait_until="domcontentloaded")
        page.wait_for_selector(".btnPlay", timeout=90000)
        page.click(".btnPlay")
        page.wait_for_function("() => { const v = document.querySelector('video'); return v && v.currentTime > 1; }", timeout=120000)
        cdp = ctx.new_cdp_session(page)
        cdp.send("Network.enable")
        start = time.time()
        measuring[0] = True
        samples, phase_of = [], lambda s: "bridé" if any(a <= s < b for a, b, _ in profile) else "libre"
        last_t, waiting_since, applied = None, None, None
        while time.time() - start < length:
            s = time.time() - start
            kbps = next((k for a, b, k in profile if a <= s < b), -1)
            if shaped:
                if kbps != applied:
                    link(kbps)
                    applied = kbps
                if int(s) % 2 == 0:
                    m = (last_session().get("measure") or {})
                    res.setdefault("server_trace", []).append((round(s), m.get("rateKbps"), m.get("lead"), m.get("served"), m.get("jumps")))
                    if int(s) % 10 == 0:
                        res.setdefault("deliveries", []).append((round(s), m.get("deliveries")))
            else:
                cdp.send("Network.emulateNetworkConditions", {"offline": False, "latency": 20, "downloadThroughput": kbps * 1000 / 8 if kbps > 0 else -1,
                                                              "uploadThroughput": -1})
            v = page.evaluate(VIDEO_JS)
            if v:
                stuck = last_t is not None and abs(v["t"] - last_t) < 0.05 and not v["paused"] and not v["ended"]
                if stuck:
                    waiting_since = waiting_since or s
                elif waiting_since is not None:
                    res["stall_s"] += s - waiting_since
                    res["stalls"] += 1
                    waiting_since = None
                if last_t is not None and v["t"] + 0.5 < last_t:
                    res["errors"].append(f"recul de la lecture à {s:.0f} s ({last_t:.1f} → {v['t']:.1f})")
                last_t = v["t"]
                samples.append({"s": round(s, 1), "phase": phase_of(s), **{k: (round(x, 2) if isinstance(x, float) else x) for k, x in v.items()}})
            time.sleep(1)
        if waiting_since is not None:
            res["stall_s"] += time.time() - start - waiting_since
            res["stalls"] += 1
        res["stall_s"] = round(res["stall_s"], 1)
        res["position"] = samples[-1]["t"] if samples else 0
        res["audio_growing"] = len(samples) > 10 and samples[-1]["audio"] > samples[len(samples) // 2]["audio"] > samples[0]["audio"]
        res["video_errors"] = sorted(set(x["err"] for x in samples if x.get("err")))
        # flux sans rupture : aucun trou dans la vidéo chargée devant la lecture, images décodées en continu hors coupures
        res["max_hole"] = round(max((x.get("hole") or 0 for x in samples), default=0), 2)
        frozen = [x["s"] for a, x in zip(samples, samples[1:]) if x["frames"] <= a["frames"] and abs(x["t"] - a["t"]) > 0.5]
        res["frozen_picture"] = frozen[:5]
        # son coupé : l'image avance normalement plus de 4 s sans aucun son décodé de plus (Chrome compte le son décodé par
        # segment entier, d'où des paliers de quelques secondes ; pendant une coupure, image et son attendent ensemble)
        mute = [x["s"] for i, a in enumerate(samples) for x in samples[i + 1:]
                if 4 <= x["s"] - a["s"] <= 6 and x["t"] - a["t"] >= 0.9 * (x["s"] - a["s"]) and x["audio"] <= a["audio"]]
        res["silent"] = mute[:5]
        # sous-titres : la ligne affichée est celle du moment (« Subtitle line N » de N*5-5 à N*5-1 s) ; on ignore les
        # instants à moins d'une demi-seconde d'un changement de ligne (relevé toutes les secondes)
        subs = [x for x in samples if x.get("sub")]
        bad = [(round(x["t"], 1), x["sub"]) for x in subs
               if (x["t"] % 5) < 3.5 and (x["t"] % 5) > 0.5 and clean(x["sub"]) != f"Subtitle line {int(x['t'] // 5) + 1}"]
        res["subtitles"] = {"shown": len(subs), "wrong": bad[:5], "wrong_count": len(bad)}
        res["overlay"] = page.evaluate("() => { const p = document.querySelector('.abr-overlay'); return p && p.style.display !== 'none' ? p.textContent : null; }")
        page.screenshot(path=str(OUT / f"lecture-{label}.png"))
        b.close()
    if shaped:
        link(-1)
    res["samples"] = samples
    return res


def subtitles_on():
    """Sous-titres toujours affichés pour le compte de test (langue anglaise : la piste SRT de la vidéo)."""
    cfg = http("GET", f"/Users/{USER_ID}").get("Configuration") or {}
    cfg.update(SubtitleMode="Always", SubtitleLanguagePreference="eng", AudioLanguagePreference="eng", PlayDefaultAudioTrack=False)
    http("POST", f"/Users/{USER_ID}/Configuration", cfg)


def browser_checks(item):
    subtitles_on()
    # même flux HLS dans les deux essais (vidéo copiée en tête) : avec l'échelle, puis sans (aucune qualité dessous)
    configure(Enabled=True, Scope="All", AdaptiveStream="Always", MaxRungs=4, DebugOverlay="Admins")
    on = browser_run(item, "echelle")
    configure(Enabled=True, Scope="All", AdaptiveStream="Always", MaxRungs=0, DebugOverlay="Off")
    off = browser_run(item, "sans-echelle")
    configure(MaxRungs=4)
    # réseau qui fait le yoyo : le lecteur choisit seul sa qualité, le serveur mesure
    configure(Enabled=True, Scope="All", AdaptiveStream="Always", MaxRungs=4, DebugOverlay="Off")
    yoyo = browser_run(item, "yoyo", YOYO, 110, shaped=True)
    yoyo["server"] = last_session()
    # formats : son AC3 5.1 ré-encodé en AAC dans chaque qualité, sous-titres SRT du fichier (baisse du réseau)
    configure(Enabled=True, Scope="All", AdaptiveStream="Always", MaxRungs=4, DebugOverlay="Off")
    fmt = browser_run(ITEMS["formats"], "formats")
    report["formats_browser"] = {k: v for k, v in fmt.items() if k != "samples"}
    fs = fmt.get("subtitles") or {}
    check(fs.get("shown", 0) >= 20 and fs.get("wrong_count", 1) == 0, f"formats (AC3 ré-encodé, SRT du fichier) : sous-titres synchrones ({fs})")
    check(fmt["playbackinfo"] == 0 and not fmt["video_errors"], f"formats : aucun redémarrage ni erreur ({fmt['playbackinfo']}, {fmt['video_errors']})")
    check(len([x for x in fmt["variants"][1:] if x[1] != (fmt["variants"][0][1] if fmt["variants"] else None)]) >= 1,
          f"formats : le lecteur a changé de qualité ({fmt['variants']})")
    report["yoyo"] = {k: v for k, v in yoyo.items() if k != "samples"}
    report["browser"] = {"with": {k: v for k, v in on.items() if k != "samples"}, "without": {k: v for k, v in off.items() if k != "samples"}}
    (OUT / "browser.json").write_text(json.dumps({"with": on, "without": off, "yoyo": yoyo}, indent=1), encoding="utf-8")
    sy = yoyo.get("server") or {}
    check(not yoyo["video_errors"] and not [e for e in yoyo["errors"] if "recul" in e],
          f"réseau en yoyo : aucune erreur de lecture ({yoyo['video_errors']}, {yoyo['errors'][:2]})")
    check(yoyo["playbackinfo"] == 0, "réseau en yoyo : aucun redémarrage de la lecture")
    sts = yoyo.get("subtitles") or {}
    check(sts.get("shown", 0) >= 20 and sts.get("wrong_count", 1) == 0, f"réseau en yoyo : sous-titres synchrones ({sts})")
    check(isinstance(sy.get("startup"), (int, float)) and 0 < sy["startup"] < 30,
          f"démarrage d'un encodage mesuré sur le serveur aux changements de qualité ({sy.get('startup')} s ; mesures {sy.get('startup_samples')})")
    # la mesure du serveur suit le réseau réel (bridé sur l'interface de Jellyfin) : pendant les plages bridées (après
    # 8 s), proche de 1,6 Mb/s ; réseau libre revenu (après 10 s), bien au-dessus. L'ancienne mesure (temps d'envoi)
    # restait vers 1 Gb/s même bridée : ce contrôle l'aurait vue.
    for name, run_ in (("réseau en yoyo", yoyo),):
        trace = [x for x in run_.get("server_trace") or [] if x[1]]
        full = run_.get("server_trace") or []
        shaped = sorted(x[1] for x in trace if any(a + 8 <= x[0] < b for a, b, _ in YOYO))
        free = [x for x in full if x[0] >= YOYO[-1][1] + 10]
        med = lambda v: v[len(v) // 2] if v else None
        check(len(shaped) >= 3 and 800 <= med(shaped) <= 3200,
              f"mesure du serveur ({name}) : réseau bridé à 1600 kb/s, le lien freine à {med(shaped)} kb/s (médiane de {len(shaped)} relevés)")
        slow = [x for x in free if x[1]]
        check(len(free) >= 3 and len(slow) <= len(free) // 4,
              f"mesure du serveur ({name}) : réseau libre revenu, le lien ne freine plus ({len(slow)} relevés sur {len(free)} disent le contraire)")
        skipped = max((x[4] or 0 for x in run_.get("server_trace") or []), default=0)
        check(skipped == 0, f"flux sans rupture ({name}) : aucun saut dans les demandes de segments ({skipped})")
    for run_ in (on, yoyo, fmt):
        check(run_["max_hole"] <= 0.1, f"flux sans rupture ({run_['label']}) : aucun trou dans la vidéo chargée devant la lecture ({run_['max_hole']} s)")
        check(not run_["frozen_picture"], f"flux sans rupture ({run_['label']}) : l'image avance avec la lecture ({run_['frozen_picture']})")
        check(not run_["silent"], f"flux sans rupture ({run_['label']}) : le son est décodé tant que la lecture avance ({run_['silent']})")
    # première qualité demandée = celle de départ ; une demande ensuite d'une autre playlist = un changement de qualité
    start = on["variants"][0][1] if on["variants"] else None
    changed = [x for x in on["variants"][1:] if x[1] != start]
    check(len(changed) >= 1, f"navigateur : le lecteur a changé de qualité pendant la baisse du réseau ({on['variants']})")
    check(on["playbackinfo"] == 0, f"navigateur : aucun redémarrage de la lecture ({on['playbackinfo']} nouvelle demande de lecture)")
    check(not [e for e in on["errors"] if "recul" in e], f"navigateur : la lecture n'a jamais reculé ({on['errors'][:3]})")
    check(on["audio_growing"], "navigateur : le son continue d'être décodé pendant toute la lecture")
    st = on.get("subtitles") or {}
    check(st.get("shown", 0) >= 20 and st.get("wrong_count", 1) == 0,
          f"navigateur : sous-titres affichés à l'écran et synchrones pendant les changements de qualité ({st})")
    check(bool(on.get("overlay")) and "Mb/s" in (on.get("overlay") or ""), f"surcouche de diagnostic affichée pendant la lecture ({(on.get('overlay') or '')[:160]})")
    check(off.get("overlay") is None or "Mb/s" in off.get("overlay"), "surcouche : rien d'anormal sans échelle")
    check(on["stall_s"] <= max(3.0, off["stall_s"] * 0.5),
          f"navigateur : coupures {on['stall_s']} s avec l'échelle contre {off['stall_s']} s sans (même réseau)")


def last_session() -> dict:
    """Dernière lecture vue par le serveur : qualités servies et mesure."""
    st = http("GET", "/AdaptiveBitrate/Status", query={"lang": "fr"})
    s = (st.get("sessions") or [{}])[0]
    return {"steps": [x.get("kbps") for x in s.get("steps") or []], "down": s.get("down"), "up": s.get("up"), "measure": s.get("server"), "startup": st.get("startup"), "startup_samples": st.get("startupSamples")}


def write_report():
    OUT.mkdir(exist_ok=True)
    (OUT / "report.json").write_text(json.dumps({"problems": problems, **report}, indent=1, ensure_ascii=False), encoding="utf-8")
    L = [f"## Adaptive Bitrate sur Jellyfin {report.get('jellyfin')}", ""]
    if report.get("ladder_transcode"):
        L += ["**Échelle (transcodage, 6 Mb/s demandés)** : " + " · ".join(f"{r} à {b // 1000} kb/s" for b, r, _ in report["ladder_transcode"]), ""]
    if report.get("ladder_remux"):
        L += ["**Échelle (vidéo copiée en tête)** : " + " · ".join(f"{r} à {b // 1000} kb/s" for b, r, _ in report["ladder_remux"]), ""]
    for s in report.get("switches", []):
        L.append(f"- Changement de qualité au segment {s['k'] + 1} : fin {s['end_a']} s, suite à {s['start_b']} s, audio {s['audio_a']} → {s['audio_b']}")
    br = report.get("browser")
    if br:
        L += ["", "| Navigateur (réseau libre 30 s, 1,6 Mb/s 60 s, libre 40 s) | Avec l'échelle | Sans |", "|---|---|---|"]
        for k, name in (("stall_s", "Coupures (s)"), ("stalls", "Nombre de coupures"), ("playbackinfo", "Demandes de lecture"), ("position", "Position atteinte (s)"), ("subtitles", "Sous-titres (affichés, faux)")):
            L.append(f"| {name} | {br['with'].get(k)} | {br['without'].get(k)} |")
        L.append(f"| Qualités demandées (s, débit) | {br['with'].get('variants')} | {br['without'].get('variants')} |")
    yo = report.get("yoyo")
    if yo:
        L += ["", "| Réseau en yoyo (1,6 Mb/s de 25 à 45 s et de 60 à 80 s, limité sur l'interface de Jellyfin) | Le lecteur choisit |", "|---|---|"]
        for k, name in (("stall_s", "Coupures (s)"), ("stalls", "Nombre de coupures"), ("playbackinfo", "Demandes de lecture"), ("position", "Position atteinte (s)"), ("video_errors", "Erreurs vidéo")):
            L.append(f"| {name} | {yo.get(k)} |")
        for k, name in (("steps", "Qualités demandées (kb/s)"), ("measure", "Mesure du serveur (fin)")):
            L.append(f"| {name} | {(yo.get('server') or {}).get(k)} |")
        tr_ = yo.get("server_trace") or []
        L.append("- Mesure du serveur pendant la lecture : " + " ".join(f"{t}s:{(r or 0) // 1000}Mb/s,{lead}s,q{q}" for t, r, lead, q, *_ in tr_[::2]))
    g = report.get("guard")
    if g:
        L += ["", f"**Protection du serveur** : {g}"]
    L += ["", "### " + ("Aucun problème détecté" if not problems else f"{len(problems)} problème(s)")] + [f"- {p}" for p in problems]
    (OUT / "report.md").write_text("\n".join(L) + "\n", encoding="utf-8")
    print("\n".join(L))


def run():
    OUT.mkdir(exist_ok=True)
    try:
        item = setup()
        api_checks(item)
        guard_checks(item)
        formats_checks(ITEMS["formats"])
        if os.environ.get("ABR_BROWSER"):
            browser_checks(item)
    except Exception as e:   # le rapport dit où le test s'est arrêté
        problems.append(f"arrêt : {type(e).__name__}: {str(e)[:300]}")
        raise
    finally:
        write_report()
    sys.exit(1 if problems else 0)


if __name__ == "__main__":
    {"media": lambda: media(sys.argv[2]), "run": run}[sys.argv[1]]()
