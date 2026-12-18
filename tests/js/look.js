/*
 * The look (1.1.0): Homestead's screens match the Jellyfin theme on the page, or wear the
 * Starkfin look.
 *
 * The rules are pure functions in profiles.js (parseCssColor, contrastRatio,
 * resolveJellyfinPaint, deriveLook, homesteadLook), so they are run here, not read:
 *   - colours parse the way getComputedStyle writes them, and anything else is refused;
 *   - a light background gets dark text;
 *   - an accent that can't be read on the background is moved until it can;
 *   - the Starkfin look is used when the background can't be read, and when the
 *     administrator's switch is on;
 *   - every look, matched or not, passes WCAG 2.2 AA: text 4.5:1 on every ground it can
 *     sit on, focus rings and control edges 3:1, text on the accent fill 4.5:1.
 * Then applyLook, executed against a stub page, and the stylesheet's own defaults, which
 * must be the Starkfin look exactly (they are what shows before applyLook runs).
 *
 *   node tests/js/look.js [profiles.js]
 */
'use strict';

const fs = require('fs');
const path = require('path');
const L = require('./_lib');
const D = require('./_stubdom');

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else {
        fails.push(name + (detail ? '  — ' + detail : ''));
        console.log('  FAIL  ' + name + (detail ? '  — ' + detail : ''));
    }
}

const SRC = L.readProfiles();
const CSS = L.extractCss();
const DASH = fs.readFileSync(path.join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');

const NAMES = ['parseCssColor', 'cssColor', 'relativeLuminance', 'contrastRatio', 'mixColors',
    'compositeColor', 'isLightGround', 'ensureContrast', 'gradientColors', 'resolveJellyfinPaint',
    'deriveLook', 'homesteadLook'];
const lookConst = (() => {
    const at = SRC.indexOf('const STARKFIN_LOOK = {');
    return at === -1 ? '' : SRC.slice(at, SRC.indexOf('};', at) + 2);
})();
ok('STARKFIN_LOOK is declared', !!lookConst);
const F = new Function(lookConst + '\n' + NAMES.map(n => L.extractFunction(SRC, n)).join('\n')
    + '\nreturn { STARKFIN_LOOK, ' + NAMES.join(', ') + ' };')();

const P = F.parseCssColor;
const C = (a, b) => F.contrastRatio(P(a), P(b));

console.log('\n── Parsing a colour ───────────────────────────────────────────');
const same = (a, b) => !!a && !!b && a.length === b.length && a.every((v, i) => Math.abs(v - b[i]) < 0.01);
ok('rgb(16, 16, 16)', same(P('rgb(16, 16, 16)'), [16, 16, 16, 1]));
ok('rgba(0, 0, 0, 0)', same(P('rgba(0, 0, 0, 0)'), [0, 0, 0, 0]));
ok('rgba with a fraction', same(P('rgba(0, 164, 220, 0.86)'), [0, 164, 220, 0.86]));
ok('the space-separated form with an alpha', same(P('rgb(0 164 220 / 50%)'), [0, 164, 220, 0.5]));
ok('percent channels', same(P('rgb(100%, 0%, 50%)'), [255, 0, 127.5, 1]));
ok('#rgb', same(P('#fff'), [255, 255, 255, 1]));
ok('#rrggbb', same(P('#0b1020'), [11, 16, 32, 1]));
ok('#rrggbbaa', same(P('#00000080'), [0, 0, 0, 128 / 255]));
ok('color(srgb ...)', same(P('color(srgb 1 0.5 0)'), [255, 127.5, 0, 1]));
ok('transparent', same(P('transparent'), [0, 0, 0, 0]));
['', 'none', 'banana', 'rgb(1, 2)', 'rgb(a, b, c)', '#12', '#1234567', 'hsl(0, 0%, 50%)', null, undefined, 42]
    .forEach(v => ok('refuses ' + JSON.stringify(v), P(v) === null));

console.log('\n── Contrast and light grounds ─────────────────────────────────');
ok('black on white is 21:1', Math.abs(C('#000', '#fff') - 21) < 0.01);
ok('white on Jellyfin blue is 2.86:1 (Jellyfin itself puts dark text there)', Math.abs(C('#fff', '#00a4dc') - 2.86) < 0.01);
ok('Jellyfin\'s Light background is light', F.isLightGround(P('rgb(242, 242, 242)')));
ok('Jellyfin\'s Dark background is not', !F.isLightGround(P('rgb(16, 16, 16)')));
ok('the Starkfin navy is not', !F.isLightGround(P('#0f1528')));

console.log('\n── What Jellyfin painted ──────────────────────────────────────');
const R = F.resolveJellyfinPaint;
const stock = R([{ color: 'rgb(16, 16, 16)', image: 'none' }, { color: 'rgb(16, 16, 16)', image: 'none' }]);
ok('Jellyfin\'s Dark: the .backgroundContainer colour', !!stock && F.cssColor(stock.base) === 'rgb(16, 16, 16)' && stock.image === '');
const fallsThrough = R([{ color: 'rgba(0, 0, 0, 0)', image: 'none' }, { color: 'rgb(242, 242, 242)', image: 'none' }]);
ok('a transparent .backgroundContainer falls back to <html>', !!fallsThrough && F.cssColor(fallsThrough.base) === 'rgb(242, 242, 242)');
ok('no .backgroundContainer at all falls back to <html>', !!R([null, { color: 'rgb(30, 30, 30)', image: 'none' }]));
const over = R([{ color: 'rgba(255, 255, 255, 0.5)', image: 'none' }, { color: 'rgb(0, 0, 0)', image: 'none' }]);
ok('a see-through layer is painted over the one below', !!over && F.cssColor(over.base) === 'rgb(128, 128, 128)');
const grad = R([{ color: 'rgba(0, 0, 0, 0)', image: 'linear-gradient(rgb(10, 10, 40), rgb(40, 10, 10))' }, { color: 'rgba(0, 0, 0, 0)', image: 'none' }]);
ok('a gradient background is kept, with its stops as grounds', !!grad && /linear-gradient/.test(grad.image) && grad.grounds.length >= 3);
ok('transparent all the way up is unreadable', R([{ color: 'rgba(0, 0, 0, 0)', image: 'none' }, { color: 'transparent', image: 'none' }]) === null);
ok('missing elements are unreadable', R([null, null]) === null && R([]) === null && R(undefined) === null);
ok('an unparsable value is unreadable', R([{ color: 'banana', image: 'none' }, { color: 'oklch(0.2 0 0)', image: 'none' }]) === null);

console.log('\n── Match Jellyfin ─────────────────────────────────────────────');
const look = (layers, accent, always) => F.homesteadLook({ layers: layers, accent: accent }, always);
const dark = look([{ color: 'rgb(16, 16, 16)', image: 'none' }, { color: 'rgb(16, 16, 16)', image: 'none' }], 'rgb(0, 164, 220)');
ok('Jellyfin\'s Dark is matched', dark.mode === 'matched' && !dark.light);
ok('its background is Jellyfin\'s own', dark.tokens['--jpf-bg'] === 'rgb(16, 16, 16)' && dark.tokens['--jpf-gate-bg'] === 'rgb(16, 16, 16)');
ok('the accent fill is Jellyfin\'s own blue', dark.tokens['--jpf-accent'] === 'rgb(0, 164, 220)');
ok('with dark text on it, as Jellyfin\'s own primary button has', dark.tokens['--jpf-on-accent'] === 'rgb(0, 0, 0)');
ok('panels are tints of the background, lighter on a dark one',
    F.relativeLuminance(P(dark.tokens['--jpf-panel'])) > F.relativeLuminance(P('rgb(16, 16, 16)')));

const light = look([{ color: 'rgb(242, 242, 242)', image: 'none' }, { color: 'rgb(242, 242, 242)', image: 'none' }], 'rgb(0, 164, 220)');
ok('Jellyfin\'s Light is matched, as light', light.mode === 'matched' && light.light);
ok('with dark text', F.isLightGround(P(light.tokens['--jpf-panel'])) && !F.isLightGround(P(light.tokens['--jpf-text-1'])));
ok('and the light scheme for native controls', light.tokens['--jpf-scheme'] === 'light');
ok('the blue fails 4.5:1 as text on it, so the accent text is darkened until it passes',
    C('rgb(0, 164, 220)', 'rgb(242, 242, 242)') < 4.5
    && light.tokens['--jpf-accent-text'] !== light.tokens['--jpf-accent']
    && C(light.tokens['--jpf-accent-text'], 'rgb(242, 242, 242)') >= 4.5);

const dim = look([{ color: 'rgb(16, 16, 16)', image: 'none' }], 'rgb(51, 51, 170)');
ok('a dark accent on a dark background is lightened for text until it passes',
    C('rgb(51, 51, 170)', 'rgb(16, 16, 16)') < 4.5 && C(dim.tokens['--jpf-accent-text'], 'rgb(16, 16, 16)') >= 4.5
    && F.relativeLuminance(P(dim.tokens['--jpf-accent-text'])) > F.relativeLuminance(P('rgb(51, 51, 170)')));
const noAccent = look([{ color: 'rgb(16, 16, 16)', image: 'none' }], '');
ok('no readable accent: the Starkfin indigo, on Jellyfin\'s background', noAccent.mode === 'matched' && noAccent.tokens['--jpf-accent'] === 'rgb(93, 85, 231)');
const gradLook = look([{ color: 'rgb(20, 20, 30)', image: 'linear-gradient(rgb(10, 10, 40), rgb(60, 20, 20))' }], 'rgb(0, 164, 220)');
ok('a gradient theme keeps its picture behind the gate', /linear-gradient/.test(gradLook.tokens['--jpf-gate-bg']) && /rgb\(\d+, \d+, \d+\)$/.test(gradLook.tokens['--jpf-gate-bg']));

console.log('\n── The Starkfin look ──────────────────────────────────────────');
const sf = F.homesteadLook(null, true);
const fallback = look([{ color: 'rgba(0, 0, 0, 0)', image: 'none' }, { color: 'rgba(0, 0, 0, 0)', image: 'none' }], 'rgb(0, 164, 220)');
ok('used when the background can\'t be read', fallback.mode === 'starkfin');
ok('and when the switch is on, whatever Jellyfin painted', look([{ color: 'rgb(242, 242, 242)', image: 'none' }], 'rgb(0, 164, 220)', true).mode === 'starkfin');
ok('the fallback and the switch are the same look', JSON.stringify(fallback.tokens) === JSON.stringify(sf.tokens));
ok('a navy gradient from #141b30 to #0b1020', sf.tokens['--jpf-bg-image'] === 'linear-gradient(180deg, #141b30 0%, #0b1020 100%)');
ok('surfaces #121729 and #171d33, border #232a45',
    sf.tokens['--jpf-panel'] === 'rgb(18, 23, 41)' && sf.tokens['--jpf-panel-2'] === 'rgb(23, 29, 51)' && sf.tokens['--jpf-border'] === 'rgb(35, 42, 69)');
ok('text #eef0f7, secondary #b9bfd6', sf.tokens['--jpf-text-1'] === 'rgb(238, 240, 247)' && sf.tokens['--jpf-text-2'] === 'rgb(185, 191, 214)');
// 1.1.18 (owner, 12 Dec): the apps' indigo #5d55e7 for fills, and #a09bf5 for accent
// text on the dark grounds, as in the apps.
ok('the indigo #5d55e7 for fills, with white on it', sf.tokens['--jpf-accent'] === 'rgb(93, 85, 231)' && sf.tokens['--jpf-on-accent'] === 'rgb(255, 255, 255)');
ok('and #a09bf5 for small accent text, the apps\' text indigo', sf.tokens['--jpf-accent-text'] === 'rgb(160, 155, 245)', sf.tokens['--jpf-accent-text']);
ok('which reads at 4.5:1 or better on both surfaces',
    C(sf.tokens['--jpf-accent-text'], '#171d33') >= 4.5 && C(sf.tokens['--jpf-accent-text'], '#121729') >= 4.5);

console.log('\n── WCAG 2.2 AA in every look ──────────────────────────────────');
function grounds(t) {
    const g = [t['--jpf-bg'], t['--jpf-panel'], t['--jpf-panel-2']].map(P);
    F.gradientColors(t['--jpf-bg-image']).forEach(s => g.push(s));
    return g;
}
function audit(label, t) {
    const g = grounds(t);
    const min = (c) => Math.min.apply(null, g.map(x => F.contrastRatio(P(c), x)));
    const bad = [];
    ['--jpf-text-1', '--jpf-text-2', '--jpf-text-3', '--jpf-accent-text', '--jpf-danger', '--jpf-warn']
        .forEach(k => { if (min(t[k]) < 4.5) bad.push(k + ' ' + min(t[k]).toFixed(2)); });
    ['--jpf-ring', '--jpf-control-border'].forEach(k => { if (min(t[k]) < 3) bad.push(k + ' ' + min(t[k]).toFixed(2)); });
    const onFill = F.contrastRatio(P(t['--jpf-on-accent']), P(t['--jpf-accent']));
    if (onFill < 4.5) bad.push('on-accent ' + onFill.toFixed(2));
    const onHover = F.contrastRatio(P(t['--jpf-on-accent']), P(t['--jpf-accent-hover']));
    if (onHover < 4.5) bad.push('on-accent hover ' + onHover.toFixed(2));
    return bad.length ? label + ': ' + bad.join(', ') : '';
}
const sweep = [];
['the Starkfin look', 'Jellyfin Dark', 'Jellyfin Light'].forEach((n, i) => {
    const r = audit(n, [sf, dark, light][i].tokens); if (r) sweep.push(r);
});
let cases = 0;
const accents = ['rgb(0, 164, 220)', 'rgb(90, 84, 214)', 'rgb(229, 9, 20)', 'rgb(255, 214, 0)', 'rgb(40, 40, 40)', 'rgb(240, 240, 240)', 'rgb(0, 128, 0)', ''];
for (let v = 0; v <= 255; v += 15) {
    [[v, v, v], [v, Math.round(v * 0.6), Math.round(v * 0.3)], [Math.round(v * 0.3), Math.round(v * 0.5), v]].forEach(rgb => {
        accents.forEach(a => {
            cases++;
            const r = audit('rgb(' + rgb.join(', ') + ') + ' + (a || 'no accent'),
                look([{ color: 'rgb(' + rgb.join(', ') + ')', image: 'none' }], a).tokens);
            if (r) sweep.push(r);
        });
    });
}
ok('text 4.5:1, rings and control edges 3:1, text on the fill 4.5:1, across '
    + (cases + 3) + ' backgrounds and accents', sweep.length === 0, sweep.slice(0, 4).join(' | '));

console.log('\n── The sheet\'s defaults are the Starkfin look ─────────────────');
const rootBlock = (() => {
    const at = CSS.indexOf('\n:root {');
    return at === -1 ? '' : CSS.slice(CSS.indexOf('{', at) + 1, CSS.indexOf('\n}', at));
})();
ok('the tokens are declared on :root, and on :root only', !!rootBlock && !/:root,\s*body\s*\{/.test(CSS));
const declared = {};
rootBlock.replace(/(--jpf-[a-z0-9-]+)\s*:\s*([^;]+);/g, (m, k, v) => { declared[k] = v.trim(); return m; });
const norm = v => { const c = P(v); return c ? F.cssColor(c) : String(v).replace(/\s+/g, ' ').trim(); };
const differ = Object.keys(sf.tokens).filter(k => !(k in declared) || norm(declared[k]) !== norm(sf.tokens[k]));
ok('every token applyLook writes has a default, equal to the Starkfin look\'s ('
    + Object.keys(sf.tokens).length + ' tokens)', differ.length === 0,
    differ.map(k => k + ' sheet ' + declared[k] + ' vs ' + sf.tokens[k]).slice(0, 4).join(' | '));

console.log('\n── applyLook, run against a stub page ─────────────────────────');
function page(paint) {
    const env = D.loadPlugin(SRC);
    const props = {};
    const attrs = {};
    const classes = new Set();
    const html = {
        style: { setProperty: (k, v) => { props[k] = v; } },
        setAttribute: (k, v) => { attrs[k] = String(v); }, getAttribute: k => (k in attrs ? attrs[k] : null),
        classList: { toggle: (c, on) => { if (on) classes.add(c); else classes.delete(c); }, contains: c => classes.has(c), add: c => classes.add(c), remove: c => classes.delete(c) }
    };
    const container = paint.container ? { which: 'container' } : null;
    const appended = [];
    env.sandbox.document.documentElement = html;
    env.sandbox.document.querySelector = sel => (sel === '.backgroundContainer' ? container : null);
    env.sandbox.document.body = { appendChild: el => { appended.push(el); el.parentNode = { removeChild: () => appended.splice(appended.indexOf(el), 1) }; } };
    env.sandbox.document.createElement = () => ({ style: {}, setAttribute() {} });
    env.sandbox.getComputedStyle = el => {
        if (el === container) return { backgroundColor: paint.container, backgroundImage: 'none' };
        if (el === html) return { backgroundColor: paint.html || 'rgba(0, 0, 0, 0)', backgroundImage: 'none' };
        if (/button-submit/.test(el.className || '')) return { backgroundColor: paint.accent || 'rgba(0, 0, 0, 0)', backgroundImage: 'none' };
        return { backgroundColor: 'rgba(0, 0, 0, 0)', backgroundImage: 'none' };
    };
    return { env, PP: env.PP, props, attrs, classes, appended };
}
{
    const p = page({ container: 'rgb(16, 16, 16)', html: 'rgb(16, 16, 16)', accent: 'rgb(0, 164, 220)' });
    p.PP.applyLook();
    ok('Jellyfin\'s Dark: the tokens go on <html>', p.props['--jpf-bg'] === 'rgb(16, 16, 16)' && p.props['--jpf-accent'] === 'rgb(0, 164, 220)');
    ok('marked matched, not light', p.attrs['data-jpf-look'] === 'matched' && !p.classes.has('jpf-look-light'));
    ok('the accent was read from a button-submit probe, which is gone again', p.appended.length === 0);
    const cache = JSON.parse(p.env.sandbox.localStorage.getItem('jellyfin_profiles_look') || 'null');
    ok('the background is cached for this account, for the head script\'s cover',
        !!cache && cache.users && cache.users.main && cache.users.main.bg === 'rgb(16, 16, 16)');

    p.PP._setLookPrefs({ AlwaysStarkfinLook: true });
    ok('the switch on: the Starkfin look', p.attrs['data-jpf-look'] === 'starkfin' && p.props['--jpf-accent'] === 'rgb(93, 85, 231)');
    p.PP._setLookPrefs({ AlwaysStarkfinLook: false });
    ok('and off again: matched', p.attrs['data-jpf-look'] === 'matched');
}
{
    const p = page({ container: 'rgb(242, 242, 242)', accent: 'rgb(0, 164, 220)' });
    p.PP.applyLook();
    ok('Jellyfin\'s Light: marked light', p.attrs['data-jpf-look'] === 'matched' && p.classes.has('jpf-look-light'));
}
{
    const p = page({ container: 'rgba(0, 0, 0, 0)', html: 'rgba(0, 0, 0, 0)' });
    p.PP.applyLook();
    ok('nothing to read and nothing cached: the Starkfin look', p.attrs['data-jpf-look'] === 'starkfin');
}
{
    const p = page({ container: 'rgba(0, 0, 0, 0)', html: 'rgba(0, 0, 0, 0)' });
    p.env.sandbox.localStorage.setItem('jellyfin_profiles_look', JSON.stringify({ users: { main: { bg: 'rgb(30, 30, 30)', image: '', accent: 'rgb(229, 9, 20)', always: false } } }));
    p.PP.applyLook();
    ok('nothing to read yet (the theme still loading): the last reading for this account',
        p.attrs['data-jpf-look'] === 'matched' && p.props['--jpf-bg'] === 'rgb(30, 30, 30)' && p.props['--jpf-accent'] === 'rgb(229, 9, 20)');
}
{
    const env = D.loadPlugin(SRC);
    let threw = null;
    try { env.PP.applyLook(); } catch (e) { threw = e; }
    ok('a page it can\'t write to does not throw', threw === null, threw && threw.message);
}

console.log('\n── The themes are gone ────────────────────────────────────────');
['homestead', 'crimson', 'starlight', 'harbor', 'nightfall', 'glass', 'harvest', 'snowfall', 'bloom'].forEach(id => {
    ok('no "' + id + '" theme in the client or the sheet', SRC.indexOf("'" + id + "'") === -1 && CSS.indexOf('"' + id + '"') === -1);
});
ok('no data-jpf-theme anywhere', SRC.indexOf('data-jpf-theme') === -1 && CSS.indexOf('data-jpf-theme') === -1);
ok('no theme route, picker or cache in the client',
    SRC.indexOf('plugins/homestead/theme') === -1 && SRC.indexOf('renderThemePicker') === -1 && SRC.indexOf('jellyfin_profiles_theme') === -1);
ok('the dashboard has the switch and no theme settings',
    /id="alwaysStarkfinLook"/.test(DASH) && !/id="defaultTheme"/.test(DASH) && !/id="allowProfileThemes"/.test(DASH));
ok('the head script no longer carries a theme table',
    fs.readFileSync(path.join(L.ROOT, 'Injection', 'WebInjection.cs'), 'utf8').indexOf('data-jpf-theme') === -1);

console.log('\n── Fonts, motion, focus and targets ───────────────────────────');
ok('no web font is loaded: device fonts only', !/@font-face|@import|fonts\.googleapis/.test(CSS));
ok('prefers-reduced-motion stops the lift and the slide-in',
    /@media \(prefers-reduced-motion: reduce\)\s*\{[\s\S]*?\.anim-fade-in\s*\{\s*animation: none;[\s\S]*?\.profile-card:hover \.profile-avatar-container/.test(CSS));
ok('a focused profile gets the ring outside the circle',
    /\.profile-card:focus \.profile-avatar \{\s*box-shadow: 0 0 0 3px var\(--jpf-bg\), 0 0 0 6px var\(--jpf-ring\)/.test(CSS));
ok('every button gets a focus ring', /\.profiles-btn:focus \{[^}]*box-shadow: 0 0 0 2px var\(--jpf-bg\), 0 0 0 4px var\(--jpf-ring\)/.test(CSS));
ok('so does every digit key', /\.pin-key:focus \{[^}]*var\(--jpf-ring\)/.test(CSS));
ok('buttons are at least 44px tall (24px is the AA floor)', /\.profiles-btn \{[^}]*min-height: 44px/.test(CSS));
ok('digit keys are 64px circles', /\.pin-key \{[^}]*width: 64px; height: 64px; border-radius: 50%/.test(CSS));
ok('the "can\'t get past" link is at least 24px tall', /\.profiles-panic-link \{[^}]*min-height: 24px/.test(CSS));
ok('every button is a pill', /\.profiles-btn \{[^}]*border-radius: 999px/.test(CSS));
ok('no hardcoded Jellyfin blue left in the sheet', !/#00a4dc/i.test(CSS));
// The avatar colours are data: a colour the user picked, stored and compared as text.
ok('the avatar palette is still literal colours', /const DEFAULT_AVATAR_COLOR = '#00A4DC';/.test(SRC));

console.log('');
if (fails.length) {
    console.log('  Failures:');
    fails.forEach(f => console.log('   - ' + f));
    console.log(pass + ' passed, ' + fails.length + ' failed');
    process.exit(1);
}
console.log(pass + ' passed, 0 failed');
