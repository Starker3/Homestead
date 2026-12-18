/*
 * Nothing the server hands back may be rendered as markup.
 *
 * The admin dashboard runs with the administrator's token. Its audit log printed the
 * device and client name of every profile switch straight into innerHTML, and those two
 * values are copied from the Authorization header of whoever switched, URL-decoded on the
 * way in. Any account on the server can switch into itself, so any account could name its
 * device <img src=x onerror=…> and have that script run as the administrator the next time
 * the Homestead settings page was opened. The audit log loads with the page, so the
 * administrator did not have to click anything. The sessions list and the orphan list had
 * the same shape.
 *
 * This runs the real render functions against hostile values and looks at what they
 * produce. Reading the source for "escapeHtml" would pass a version that escapes one field
 * and forgets the next, which is how this happened.
 *
 * Point it at older files to watch it fail (argv[2] is the client script, argv[3] the
 * dashboard):
 *
 *     node tests/js/dashboardxss.js /old/profiles.js /old/profilesDashboard.html
 */
'use strict';

const fs = require('fs');
const vm = require('vm');
const L = require('./_lib');

let pass = 0;
const fails = [];
function ok(name, cond) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name); }
}

// What WebUtility.UrlDecode makes of Device="%3Cimg%20src%3Dx%20onerror%3Dalert(1)%3E".
const EVIL = '<img src=x onerror=alert(1)>';
const EVIL_ATTR = '" onmouseover="alert(1)';

/** True when the payload survived as markup rather than text. */
function live(html) {
    return html.indexOf('<img src=x') !== -1 || html.indexOf('" onmouseover="') !== -1;
}

// ── The dashboard ────────────────────────────────────────────────────────────

const script = L.dashboardScript(L.readDashboard());

/** Builds one callable out of the named dashboard functions, or null if any is missing. */
function dashboardFns(names, entry) {
    let src;
    try {
        src = names.map(n => L.extractFunction(script, n)).join('\n');
    } catch (e) {
        return null;
    }
    return new Function('arg1', 'arg2', 'let auditEntries = arg2 || [];\n' + src + '\nreturn ' + entry + ';');
}

function fakePage(extra) {
    const els = Object.assign({
        '#auditLogsList': { innerHTML: '' },
        '#auditCount': { textContent: '' },
        '#auditFilter': { value: '' },
        '#auditFrom': { value: '' },
        '#auditTo': { value: '' },
        '#orphansResult': { innerHTML: '', querySelector: () => null },
    }, extra || {});
    return { els, querySelector: s => els[s] || null };
}

console.log('\n── The audit log, which loads with the page ────────────────────');
{
    const render = dashboardFns(
        ['escapeHtml', 'auditField', 'auditMatches', 'auditVisible', 'renderAuditLogs'],
        'renderAuditLogs(arg1)');
    const fields = ['DeviceName', 'Client', 'MasterUsername', 'TargetUsername', 'IpAddress'];
    fields.forEach(field => {
        const entry = { Timestamp: '2026-09-27T05:00:00Z', MasterUsername: 'a', TargetUsername: 'b',
                        DeviceName: 'tv', Client: 'web', IpAddress: '1.2.3.4' };
        entry[field] = EVIL;
        const page = fakePage();
        render(page, [entry]);
        const html = page.els['#auditLogsList'].innerHTML;
        ok(field + ' is rendered as text', html.indexOf('&lt;img src=x') !== -1 && !live(html));
    });
}

console.log('\n── The signed-in sessions list ─────────────────────────────────');
{
    const rows = dashboardFns(['escapeHtml', 'sessionRowsHtml'], 'sessionRowsHtml(arg1)');
    ok('the rows are built by a function a test can run', rows !== null);
    if (rows) {
        const hostile = {
            isSubProfile: true, username: EVIL, masterUsername: EVIL, deviceName: EVIL,
            client: EVIL, nowPlaying: EVIL, lastActivity: '2026-09-27T05:00:00Z',
            userId: EVIL_ATTR, deviceId: EVIL_ATTR
        };
        const html = rows([hostile]);
        ok('no field of a session is rendered as markup', !live(html));
        ok('and the values are still shown', html.split('&lt;img src=x').length - 1 >= 5);
        ok('a device id cannot leave its data attribute', html.indexOf('data-device="&quot; onmouseover') !== -1);
    }
}

console.log('\n── The orphan scan ─────────────────────────────────────────────');
{
    const render = dashboardFns(['escapeHtml', 'renderOrphans'], 'renderOrphans(arg1, arg2)');
    ok('renderOrphans can be run', render !== null);
    if (render) {
        // renderOrphans binds its apply button after rendering.
        const page = fakePage({ '#applyOrphansBtn': { addEventListener() {} } });
        let threw = null;
        try {
            // arg2 doubles as auditEntries in the wrapper; renderOrphans ignores that.
            render.call(null, page, {
                orphans: [{ profileName: EVIL, reason: EVIL }],
                deadGroups: [{ code: EVIL }],
                deadMembers: []
            });
        } catch (e) { threw = e; }
        const html = page.els['#orphansResult'].innerHTML;
        ok('it renders without throwing', threw === null);
        ok('profile names, reasons and codes are text', html.length > 0 && !live(html));
    }
}

console.log('\n── The import summary ──────────────────────────────────────────');
{
    const summary = dashboardFns(['importSummary'], 'importSummary(arg1)');
    ok('the summary is built by a function a test can run', summary !== null);
    if (summary) {
        const text = summary({ mappings: 1, devices: 0, homesteads: 0, droppedMappings: [EVIL] });
        ok('it names the skipped profiles', text.indexOf(EVIL) !== -1);
        // no device or Homestead counts any more; what was left out is named.
        const old = summary({ mappings: 2, devices: 0, homesteads: 0, ignored: ['KnownDevices', 'HomesteadGroups', 'CrossHouseholdEntries'] });
        ok('an older export: no "0 device(s)", and the devices and links are named as left out',
           old.indexOf('device(s)') === -1 && /Left out[^.]*devices, household links\./.test(old), old);
    }
    ok('and the page escapes that text before it becomes markup',
       /innerHTML\s*=\s*'<span class="jpf-dim">'\s*\+\s*escapeHtml\(importSummary\(res\)\)/.test(script));
}

console.log('\n── the import dry run ─────────────────────');
{
    const planText = dashboardFns(['importPlanText'], 'importPlanText(arg1)');
    ok('the dry run is shown by a function a test can run', planText !== null);
    if (planText) {
        const text = planText({
            retire: [{ id: 'a', name: 'Teen' }],
            change: [{ id: 'b', name: EVIL, fields: ['PIN', 'libraries'] }],
            bringBack: [{ id: 'c', name: 'Kids' }],
            add: [], droppedMappings: []
        });
        const more = planText({ bringBack: [{ id: 'q', name: EVIL, staysOff: true }], settings: ['the emergency disable code', EVIL] });
        const withAccounts = planText({ add: [{ id: 'a', name: 'Kids', account: EVIL }], bringBack: [{ id: 'b', name: 'Teen', account: 'Bard_teen' }] });
        ok('added and brought-back profiles show their Jellyfin account',
           /Add 1 profile\(s\): Kids \(account /.test(withAccounts) && withAccounts.indexOf(EVIL) !== -1 && /Teen \(account Bard_teen\)/.test(withAccounts), withAccounts);
        ok('it names the settings a file would change, and a profile that stays off',
           /Change these settings[^.]*the emergency disable code/.test(more) && /stay turned off[^.]*/.test(more) && more.indexOf(EVIL) !== -1, more);
        ok('it names who would be retired, changed (and in what) and brought back',
           /Retire 1 profile\(s\)[^.]*Teen/.test(text) && text.indexOf(EVIL + ' (PIN, libraries)') !== -1 && /Bring back 1 retired profile\(s\)[^.]*Kids/.test(text), text);
        ok('and says a copy is saved first', /dated copy/.test(text));
        ok('a file that changes nothing says so', /changes no profiles/.test(planText({})));
    }
    ok('the page escapes the dry run before it becomes markup', /escapeHtml\(importPlanText\(plan\)\)/.test(script));
    // Import configuration and a saved copy's Restore… both go through previewThenApply: the dry
    // run first, the confirmed request only from the preview's Import button.
    const both = script.match(/previewThenApply\(page, box, function \(\) \{ return post\(\{ dryRun: true \}\); \}, function \(hash\) \{ return post\(\{ confirm: true, plan: hash \}\); \}\)/g) || [];
    const preview = L.extractFunction(script, 'previewThenApply') || '';
    ok('the page asks for the dry run first, and confirms only from its Import button (import and restore)',
       both.length === 2 && /#importApplyBtn'\)\.addEventListener\('click'[\s\S]*apply\(plan && plan\.planHash\)\.then/.test(preview) && /dryRun\(\)\.then\(function \(plan\) \{[\s\S]*show\(plan, null\)/.test(preview) && (preview.match(/apply\(/g) || []).length === 1, both.length + '');
    // the confirmation carries the plan shown; a 409 shows the plan as it is now.
    ok('a 409 (the plan changed since) shows the new plan to confirm again, escaped',
       /err\.status === 409[\s\S]*err\.json\(\)\.then\(function \(fresh\) \{\s*show\(fresh,/.test(preview) && /escapeHtml\(note\)/.test(preview) && /escapeHtml\(importPlanText\(plan\)\)/.test(preview));
    ok('the summary names the copy taken first', /res\.backup/.test(script));
}

console.log('\n── 1.1.22: saved copies and retired profiles ───────────────────');
{
    const copies = dashboardFns(['escapeHtml', 'backupRowsHtml'], 'backupRowsHtml(arg1)');
    ok('the saved copies are built by a function a test can run', copies !== null);
    if (copies) {
        const html = copies([{ name: EVIL_ATTR + EVIL, savedUtc: '2026-12-16T00:26:00Z', size: 2048, readable: true, households: 1, profiles: EVIL }]);
        ok('no field of a saved copy is rendered as markup', !live(html), html);
        ok('a name cannot leave its data attribute', html.indexOf('data-name="&quot; onmouseover') !== -1);
        ok('a copy that won\'t read has no Restore…', copies([{ name: 'x', readable: false }]).indexOf('jpf-restore-btn') === -1);
        ok('no copies: says so', /No saved copies yet/.test(copies([])));
    }
    const retired = dashboardFns(['escapeHtml', 'retiredRowsHtml'], 'retiredRowsHtml(arg1)');
    ok('the retired profiles are built by a function a test can run', retired !== null);
    if (retired) {
        const html = retired([
            { id: EVIL_ATTR, account: EVIL, name: EVIL, household: EVIL, hasRow: true, turnedOff: true },
            { id: 'b', account: EVIL, name: null, household: null, hasRow: false }
        ]);
        ok('no field of a retired profile is rendered as markup', !live(html), html);
        ok('an id cannot leave its data attribute', html.indexOf('data-id="&quot; onmouseover') !== -1);
        ok('one with a row has Bring back, and says its old sign-ins stay ended', (html.match(/jpf-bringback-btn/g) || []).length === 1 && /sign-ins stay ended/.test(html));
        ok('one without a row says in plain words why it can\'t come back here', /no longer has a profile row/.test(html) && /Import or restore a copy that has it/.test(html));
    }
    ok('a copy\'s name and a profile id are encoded into the route, not pasted in',
       /admin\/backups\/'\s*\+\s*encodeURIComponent\(/.test(script) && /admin\/retired\/'\s*\+\s*encodeURIComponent\(/.test(script));
    ok('failures show the server\'s words escaped', /escapeHtml\(said \|\| fallback\)/.test(script));
    ok('the Bring back question escapes the name (review info a)', /'Bring back ' \+ escapeHtml\(btn\.getAttribute\('data-name'\)\)/.test(script));
}

console.log('\n── escapeHtml itself ───────────────────────────────────────────');
{
    const esc = dashboardFns(['escapeHtml'], 'escapeHtml(arg1)');
    ok('a number is escaped rather than thrown on', (() => { try { return esc(0) === '0'; } catch (e) { return false; } })());
    ok('null is empty', esc(null) === '');
}

// ── The client ───────────────────────────────────────────────────────────────

console.log('\n── Server messages are escaped ─────────────────────────────────');
// Homestead: the Homestead panel that named other households' people is removed.
{
    // showAlert renders its message as markup because translations carry tags. What goes
    // into it from a server response must therefore be escaped at the call site.
    const client = fs.readFileSync(L.profilesPath(), 'utf8');
    ok('no server error message is interpolated raw', client.indexOf('{ message: err.message }') === -1);
}

console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
if (fails.length) process.exit(1);
