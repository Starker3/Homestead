// the settings page's "Library pictures" tab.
//
// An administrator sees, for each library, the safe picture each level of age-limited accounts
// gets and which title it was made from, can remake a library's pictures (or all of them), and
// can rule a title out ("Never use this title"), with the ruled-out titles listed to allow again.
// Runs the real renderLibraryArt against sample answers from GET admin/library-art.
//
//   node tests/js/libartadmin1120.js "" [path/to/profilesDashboard.html]

'use strict';
const vm = require('vm');
const L = require('./_lib');

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail !== undefined ? ' — ' + detail : '')); }
}

const html = L.readDashboard();
const script = L.dashboardScript(html);

console.log('\n── The tab ─────────────────────────────────────────────────────');
ok('a "Library pictures" tab and its panel', /data-tab="libraryart"[^>]*>Library pictures</.test(html) && /data-panel="libraryart"/.test(html));
ok('Regenerate all, and a place for the libraries and ruled-out titles',
    /id="libraryArtRegenerateAll"/.test(html) && /id="libraryArtList"/.test(html) && /id="libraryArtSkipped"/.test(html));
ok('it loads from GET admin/library-art', /plugins\/homestead\/admin\/library-art'/.test(script) || /'admin\/library-art'/.test(script));
ok('regenerate posts admin/library-art/regenerate', /admin\/library-art\/regenerate/.test(script));
ok('never use / use again posts admin/library-art/skip', /admin\/library-art\/skip/.test(script));

let render = null;
try {
    const src = L.extractFunction(script, 'escapeHtml') + '\n' + L.extractFunction(script, 'renderLibraryArt') + '\nthis.render = renderLibraryArt;';
    const sandbox = { ApiClient: { getUrl: (p, q) => '/' + p + (q ? '?' + Object.keys(q).map(k => k + '=' + q[k]).join('&') : '') } };
    vm.createContext(sandbox);
    vm.runInContext(src, sandbox);
    render = sandbox.render;
} catch (e) { ok('renderLibraryArt exists', false, e.message); }

if (render) {
    const LIB = '11111111111111111111111111111111';
    const sample = {
        enabled: true, reason: null,
        levels: [
            { key: 'aaaaaaaaaaaaaaaa', ageLimit: 12, accounts: ['Kids', 'Sam'], blockedTags: [], allowedTags: [] },
            { key: 'bbbbbbbbbbbbbbbb', ageLimit: null, accounts: ['Ruby'], blockedTags: ['Gore'], allowedTags: [] },
        ],
        libraries: [
            { id: LIB, name: 'Movies <&>', textOnly: false, pictures: [
                { level: 'aaaaaaaaaaaaaaaa', hash: '0123456789abcdef', text: false, sourceId: '22222222222222222222222222222222', sourceName: 'Paddington "2"', createdUtc: '2026-12-14T09:00:00Z' },
                { level: 'bbbbbbbbbbbbbbbb', hash: 'fedcba9876543210', text: true, sourceId: null, sourceName: null, createdUtc: '2026-12-14T09:00:00Z' },
            ] },
            { id: '33333333333333333333333333333333', name: 'Music', textOnly: true, pictures: [] },
        ],
        skipped: [{ id: '44444444444444444444444444444444', name: 'Scary Film' }],
    };
    const out = render(sample);
    ok('each picture is shown from its hs- address, small', out.includes('/Items/' + LIB + '/Images/Primary?tag=hs-0123456789abcdef&amp;maxWidth=320'), out.slice(0, 300));
    ok('with the level it is for: age and accounts', /Up to age 12/.test(out) && /Kids, Sam/.test(out));
    ok('a tags-only level says its tags', /Gore/.test(out) && /Ruby/.test(out));
    ok('and the title it was made from', out.includes('Paddington &quot;2&quot;'));
    ok('a text tile says so', /Library name only/.test(out));
    ok('"Never use this title" for a picture made from a title', /data-skip="22222222222222222222222222222222"/.test(out) && /Never use this title/.test(out));
    ok('  none for a text tile', (out.match(/data-skip=/g) || []).length === 1);
    ok('Regenerate per library', out.includes('data-regenerate="' + LIB + '"'));
    ok('names are escaped', out.includes('Movies &lt;&amp;&gt;') && !out.includes('Movies <&>'));
    ok('a music library says it always shows its name (no rated titles to draw from)', /Music[\s\S]{0,400}always shows the library name/.test(out));
    ok('ruled-out titles are listed, with "Use again"', /Scary Film/.test(out) && /data-unskip="44444444444444444444444444444444"/.test(out));
    const off = render({ enabled: false, reason: "Jellyfin's ImageController isn't loaded", levels: [], libraries: [], skipped: [] });
    ok('off: says so, and why', /off/i.test(off) && off.includes('ImageController'));
    const none = render({ enabled: true, levels: [], libraries: [{ id: LIB, name: 'Movies', pictures: [] }], skipped: [] });
    ok('no age-limited accounts: says there is nothing to show', /No age-limited/i.test(none));
}

console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
if (fails.length) process.exit(1);
