// Homestead 1.1.12: three small fixes from the review of 1.1.10.
//   1. Server messages and the web's strings say "household PIN" and "main account", never "master".
//   2. The sign-in clean-up and the route classifier name the route exactly (#2's _routeName): a
//      search for "login" no longer signs you out.
//   3. A server sentence sent as a JSON string is shown as the sentence, not as raw JSON.
//
//   node tests/js/homestead1112.js
'use strict';
const fs = require('fs');
const path = require('path');
const L = require('./_lib');
const D = require('./_stubdom');
const SRC = L.readProfiles();

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}

(async () => {
    console.log('\n── 1. "household PIN" and "main account", never "master" ──────────');
    {
        // Every string literal the server answers with: BadRequest/Unauthorized/NotFound/Refuse/StatusCode/Ok.
        const dirs = ['Controllers', 'Auth'];
        const hits = [];
        for (const d of dirs) {
            for (const f of fs.readdirSync(path.join(L.ROOT, d)).filter(n => n.endsWith('.cs'))) {
                const text = fs.readFileSync(path.join(L.ROOT, d, f), 'utf8');
                text.split('\n').forEach((line, i) => {
                    if (/^\s*\/\//.test(line)) return;
                    const m = /(BadRequest|Unauthorized|NotFound|Refuse|StatusCode|Conflict|ObjectResult)\([^)]*"([^"]*[Mm]aster[^"]*)"/.exec(line);
                    if (m) hits.push(d + '/' + f + ':' + (i + 1) + ' ' + m[2]);
                    const c = /internal const string \w+ = "([^"]*[Mm]aster[^"]*)"/.exec(line);
                    if (c) hits.push(d + '/' + f + ':' + (i + 1) + ' ' + c[1]);
                });
            }
        }
        ok('no server answer says "master" (the web and the apps say "household PIN" and "main account")', hits.length === 0, hits.join(' | '));
        const BASE = fs.readFileSync(path.join(L.ROOT, 'Controllers', 'ProfilesBaseController.cs'), 'utf8');
        ok('  a wrong household PIN is "That isn\'t the household PIN."', /refusal = BadRequest\(WrongHouseholdPinMessage\);/.test(BASE)
            && /WrongHouseholdPinMessage = "That isn't the household PIN\.";/.test(BASE));
        const st = SRC.indexOf('const EN_STRINGS = {');
        const en = SRC.slice(st, SRC.indexOf('\n    };', st));
        const masterStrings = (en.match(/'[^']+':\s*(?:'(?:[^'\\]|\\.)*'|"(?:[^"\\]|\\.)*")/g) || []).filter(x => /:\s*['"].*master/i.test(x));
        ok('no English string on the web says "master"', masterStrings.length === 0, masterStrings.join(' | '));
        const env = D.loadPlugin(SRC);
        ok('the web still words an older server\'s "Invalid Master PIN code." as a wrong household PIN', /household PIN/i.test(env.PP._pinWording('Invalid Master PIN code.')));
        ok('  and the new sentence too', /household PIN/i.test(env.PP._pinWording("That isn't the household PIN.")));
        const DASH = fs.readFileSync(path.join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');
        const visible = ['No master accounts found.', 'point at a master account', "'Master <strong>'", 'Every master account', 'left on the master account'];
        ok('the administrator\'s page says "main account" too', visible.every(v => DASH.indexOf(v) === -1), visible.filter(v => DASH.indexOf(v) !== -1).join(' | '));
    }

    console.log('\n── 2. A search for "login" doesn\'t sign you out ─────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        env.sandbox.localStorage.setItem(PP.config.masterStorageKey, JSON.stringify({ masterUserId: 'main' }));
        PP._sessionSet(PP.config.activeSessionKey, 'kid-token');
        env.sandbox.window.location.pathname = '/web/';
        env.sandbox.window.location.hash = '#/search?query=login.html';
        PP.validateSessionState();
        ok('a search for "login.html" keeps the household and the profile session', !!env.sandbox.localStorage.getItem(PP.config.masterStorageKey) && PP.isProfileSessionActive());
        env.sandbox.window.location.hash = '#/details?id=selectserver';
        PP.validateSessionState();
        ok('  and an address naming "selectserver" too', !!env.sandbox.localStorage.getItem(PP.config.masterStorageKey) && PP.isProfileSessionActive());
        env.sandbox.window.location.hash = '#/login?serverid=x';
        PP.validateSessionState();
        ok('the sign-in page itself still forgets them', !env.sandbox.localStorage.getItem(PP.config.masterStorageKey) && !PP.isProfileSessionActive());
        ok('the route check classifies the sign-in page by the same exact name', /const isSignIn = this\._isSignInRoute\(\);/.test(SRC)
            && !/hash\.includes\('login'\)/.test(SRC) && !/hash\.includes\('selectserver'\)/.test(SRC));
    }

    console.log('\n── 3. Server sentences, not raw JSON ─────────────────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        let shown = null;
        PP.showAlert = (title, message) => { shown = message; };
        env.setRespond(() => ({ status: 400, body: '"Choose the profile\\u0027s devices from this household\\u0027s own devices."' }));
        await PP._saveOwnPicture({ libraryId: 'starter-fox' });
        await env.settle();
        ok('a JSON string body is shown as its sentence (no quotes, no \\u0027)', !!shown && /Choose the profile(&#039;|')s devices/.test(shown) && !/\\u0027/.test(shown) && !/&quot;Choose/.test(shown), String(shown));
        env.setRespond(() => ({ status: 403, body: { error: 'restricted-profile', message: 'Ask the main account to change this.' } }));
        shown = null;
        await PP._saveOwnPicture({ libraryId: 'starter-fox' });
        await env.settle();
        ok('  a JSON refusal ({error, message}) shows its message', !!shown && /Ask the main account to change this\./.test(shown) && !/restricted-profile/.test(shown), String(shown));
        const sites = (SRC.match(/res\.text\(\)\.then\(/g) || []).length;
        const parsed = (SRC.match(/res\.text\(\)\.then\(serverText\)\.then\(/g) || []).length;
        ok('every server error the web reads goes through serverText', sites === parsed && sites > 10, parsed + ' of ' + sites);
        const DASH = fs.readFileSync(path.join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');
        ok('  the administrator\'s page too', /res\.text\(\)\.then\(serverText\)\.then\(function \(t\)/.test(DASH));
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
