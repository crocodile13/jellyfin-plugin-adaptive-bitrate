// Tests de la page de configuration dans un DOM simulé : cd tests/client && npm install --no-save jsdom@24.1.3 && node configpage.test.mjs
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import assert from 'node:assert/strict';
import { JSDOM } from 'jsdom';

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, '../..');
const HTML = readFileSync(join(root, 'src/Jellyfin.Plugin.AdaptiveBitrate/Web/configPage.html'), 'utf8');
const EN = JSON.parse(readFileSync(join(root, 'src/AdaptiveBitrate.Core/english.json'), 'utf8'));
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
let failures = 0;
async function test(name, fn) {
    try { await fn(); console.log('ok   ' + name); } catch (e) { failures++; console.log('ÉCHEC ' + name + '\n     ' + (e.stack || e)); }
}

const CFG = { Enabled: true, Scope: 'Remote', MaxRungs: 4, Step: 0.6, MinBitrateKbps: 700, RungsAbove: 0, AboveCapKbps: 0, AdaptiveStream: 'Auto', DirectHeadroom: 2, ExcludedClients: '', Language: 'System' };
const STATUS = { jellyfin: '12.4.0.0', tested: true, compatible: true, sessions: [
    { title: 'Film <b>gras</b>', client: 'Jellyfin Web', offered: 5, down: 2, up: 1, steps: [{ kbps: 8108 }, { kbps: 2880 }, { kbps: 1728 }, { kbps: 4800 }],
      server: { rateKbps: 9100 } }], startup: 1.4, lastSkip: 'lecteur du réseau local',
    guard: { enabled: true, encodes: 2, max: 3, hardware: false, cores: 8, slow: 0, breakerOpen: false, failures: 1, lastLimit: { at: '2026-11-30T10:00:00Z', reason: 'plafond d\'encodages simultanés atteint' } },
    encoding: { hardware: 'none', throttling: true, throttleDelay: 180, segmentDeletion: false, segmentKeep: 720, transcodeFreeMb: 2600, diskRefusal: null, capacity: [{ mbps: 8, streams: 2 }, { mbps: 20, streams: 0 }] } };

async function open(cfg, opts) {
    const dom = new JSDOM('<!doctype html><html lang="' + ((opts && opts.lang) || 'fr') + '"><body>' + HTML.replace(/^[\s\S]*<body>|<\/body>[\s\S]*$/g, '') + '</body></html>',
        { runScripts: 'outside-only', pretendToBeVisual: true });
    const w = dom.window;
    const saved = [];
    w.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} };
    w.ApiClient = {
        getUrl: (p, q) => '/' + p + (q ? '?' + new URLSearchParams(q) : ''),
        getPluginConfiguration: () => Promise.resolve(JSON.parse(JSON.stringify(cfg))),
        updatePluginConfiguration: (id, c) => { saved.push(JSON.parse(JSON.stringify(c))); return Promise.resolve({}); },
        ajax: (o) => {
            const u = o.url.split('?')[0];
            if (u === '/AdaptiveBitrate/I18n') { return Promise.resolve((opts && opts.i18n) || { lang: 'fr', dict: {} }); }
            if (u === '/AdaptiveBitrate/Status') { return Promise.resolve((opts && opts.status) || STATUS); }
            return Promise.reject(new Error('inattendu : ' + u));
        },
    };
    for (const s of w.document.querySelectorAll('script')) { w.eval(s.textContent); }
    w.document.getElementById('AdaptiveBitrateConfigPage').dispatchEvent(new w.Event('pageshow'));
    await wait(30);
    return { w, d: w.document, saved };
}

await test('réglages lus, état et lectures récentes affichés (texte brut, rien d\'injecté)', async () => {
    const { d } = await open(CFG);
    assert.equal(d.getElementById('abrEnabled').checked, true);
    assert.equal(d.getElementById('abrScope').value, 'Remote');
    assert.equal(d.getElementById('abrMaxRungs').value, '4');
    assert.match(d.getElementById('abrHealth').textContent, /12\.4\.0\.0 : testé/);
    const cells = [...d.querySelectorAll('#abrSessions td')].map((c) => c.textContent);
    assert.ok(cells.includes('Film <b>gras</b>'), 'titre affiché tel quel');
    assert.equal(d.querySelector('#abrSessions b'), null);
    assert.ok(cells.includes('8108 → 2880 → 1728 → 4800'));
    assert.ok(cells.includes('le lien freine : 9100 kb/s'));
    assert.match(d.getElementById('abrHealth').textContent, /Protection du serveur : 2 encodage\(s\) vidéo en cours sur 3 au plus · 1 encodage\(s\) en échec récents\./);
    assert.match(d.getElementById('abrHealth').textContent, /Dernière lecture limitée par la protection : plafond d'encodages simultanés atteint/);
    assert.match(d.getElementById('abrHealth').textContent, /Démarrage d'un encodage sur ce serveur : 1,4 s/);
    assert.match(d.getElementById('abrHealth').textContent, /Dernière lecture sans échelle : lecteur du réseau local\./);
    assert.match(d.getElementById('abrHealth').textContent, /Dossier des transcodages : 2,6 Go libres/);
    assert.match(d.getElementById('abrHealth').textContent, /film de 2 h\) : 2 à 8 Mb\/s · 0 à 20 Mb\/s\./);
    assert.match(d.getElementById('abrHealth').textContent, /sans accélération matérielle .* · limitation de l'encodage après 180 s · segments gardés/);
});

await test('réglage sans effet : grisé avec la raison ; plugin coupé : tout grisé ; valeurs gardées', async () => {
    const { w, d } = await open(CFG);
    const cap = d.getElementById('abrAboveCapKbps');
    assert.equal(cap.disabled, true);
    assert.match(cap.closest('[data-key]').querySelector('.abr-why').textContent, /aucune qualité plus haute proposée/);
    d.getElementById('abrRungsAbove').value = '1';
    d.getElementById('abrRungsAbove').dispatchEvent(new w.Event('input'));
    assert.equal(cap.disabled, false);
    d.getElementById('abrEnabled').checked = false;
    d.getElementById('abrEnabled').dispatchEvent(new w.Event('change'));
    assert.equal(d.getElementById('abrMaxRungs').disabled, true);
    assert.match(d.getElementById('abrMaxRungs').closest('[data-key]').querySelector('.abr-why').textContent, /plugin coupé/);
    assert.equal(d.getElementById('abrMaxRungs').value, '4');
});

await test('protection du serveur : cochée par défaut, chaque mesure grisée avec la raison quand ce qui la fait exister est coupé', async () => {
    const { w, d } = await open(CFG);
    for (const k of ['Protection', 'GuardDisk', 'GuardEncodes', 'GuardReduce', 'GuardSlow', 'GuardFailures']) {
        assert.equal(d.getElementById('abr' + k).checked, true, k + ' cochée (absente de la configuration : défaut)');
    }
    assert.equal(d.getElementById('abrMaxEncodes').value, '0');
    d.getElementById('abrGuardEncodes').checked = false;
    d.getElementById('abrGuardEncodes').dispatchEvent(new w.Event('change'));
    assert.equal(d.getElementById('abrMaxEncodes').disabled, true);
    assert.match(d.getElementById('abrGuardReduce').closest('[data-key]').querySelector('.abr-why').textContent, /plafond d'encodages coupé/);
    d.getElementById('abrProtection').checked = false;
    d.getElementById('abrProtection').dispatchEvent(new w.Event('change'));
    for (const k of ['GuardDisk', 'GuardEncodes', 'GuardSlow', 'GuardFailures']) {
        assert.equal(d.getElementById('abr' + k).disabled, true, k);
        assert.match(d.getElementById('abr' + k).closest('[data-key]').querySelector('.abr-why').textContent, /protection du serveur coupée/);
    }
    assert.equal(d.getElementById('abrProtection').disabled, false, 'l\'interrupteur général reste utilisable');
});

await test('protection du serveur : chaque case et le plafond sont enregistrés', async () => {
    const { w, d, saved } = await open({ ...CFG, Protection: true, GuardSlow: false, MaxEncodes: 4 });
    assert.equal(d.getElementById('abrGuardSlow').checked, false);
    d.getElementById('abrGuardFailures').checked = false;
    d.getElementById('abrMaxEncodes').value = '6';
    d.getElementById('abrForm').dispatchEvent(new w.Event('submit', { cancelable: true }));
    await wait(30);
    const c = saved[0];
    assert.deepEqual([c.Protection, c.GuardDisk, c.GuardEncodes, c.GuardReduce, c.GuardSlow, c.GuardFailures, c.MaxEncodes], [true, true, true, true, false, false, 6]);
    assert.equal('ServerControl' in c, false, 'plus de pilotage par le serveur');
});

await test('enregistrer : chaque champ revient dans la configuration (nombres, applications exclues)', async () => {
    const { w, d, saved } = await open(CFG);
    d.getElementById('abrScope').value = 'All';
    d.getElementById('abrStep').value = '0.7';
    d.getElementById('abrAdaptiveStream').value = 'Always';
    d.getElementById('abrExcludedClients').value = 'Kodi\nRoku';
    d.getElementById('abrForm').dispatchEvent(new w.Event('submit', { cancelable: true }));
    await wait(30);
    assert.equal(saved.length, 1);
    assert.deepEqual({ Scope: saved[0].Scope, Step: saved[0].Step, AdaptiveStream: saved[0].AdaptiveStream, ExcludedClients: saved[0].ExcludedClients, MaxRungs: saved[0].MaxRungs },
        { Scope: 'All', Step: 0.7, AdaptiveStream: 'Always', ExcludedClients: 'Kodi\nRoku', MaxRungs: 4 });
});

await test('en anglais : textes du serveur, rien en français', async () => {
    const { d } = await open(CFG, { lang: 'en', i18n: { lang: 'en', dict: EN } });
    assert.equal(d.querySelector('[data-t="Enregistrer"]').textContent, 'Save');
    assert.match(d.getElementById('abrHealth').textContent, /12\.4\.0\.0: tested/);
    const french = [...d.querySelectorAll('[data-t]')].filter((e) => e.textContent === e.getAttribute('data-t') && /[éèàç]/.test(e.textContent));
    assert.deepEqual(french.map((e) => e.textContent), []);
});

await test('Jellyfin incompatible : dit clairement que la playlist n\'est pas modifiée', async () => {
    const { d } = await open(CFG, { status: { ...STATUS, compatible: false, sessions: [] } });
    assert.match(d.getElementById('abrHealth').textContent, /ne la modifie pas/);
    assert.match(d.getElementById('abrSessions').textContent, /Aucune lecture/);
});

console.log(failures ? failures + ' test(s) en échec' : '\ntous les tests passent');
process.exitCode = failures ? 1 : 0;
