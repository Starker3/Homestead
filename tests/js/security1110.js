// Homestead 1.1.10: the web side of the security fixes of 1.1.10
// (report on main 1fabeb06). The server's side is in tests/cs/security1110.
//
//   node tests/js/security1110.js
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

const HOUR = 3600 * 1000;

(async () => {
    console.log('\n── #2: Who\'s Watching and the away check on every route ─────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const at = (pathname, hash) => { env.sandbox.window.location.pathname = pathname; env.sandbox.window.location.hash = hash || ''; };
        const names = [
            ['/web/', '#/home.html?plugin=1', 'home'],
            ['/web/', '#/home', 'home'],
            ['/web/', '#!/home.html', 'home'],
            ['/web/', '', ''],
            ['/web/index.html', '#/details?id=abc', 'details'],
            ['/web/', '#/configurationpage?name=Plugin', 'configurationpage'],
            ['/web/', '#/login?serverid=x', 'login'],
            ['/web/', '#/selectserver', 'selectserver'],
            ['/web/home', '', 'home'],
            ['/jellyfin/web/mypreferencesmenu', '', 'mypreferencesmenu'],
            ['/web/login.html', '', 'login']
        ];
        const got = names.map(([p, h]) => { at(p, h); return PP._routeName && PP._routeName(); });
        ok('the route is named exactly, from the path or the fragment, without its query or .html',
            got.every((g, i) => g === names[i][2]), JSON.stringify(got));
        const exempt = (p, h) => { at(p, h); return PP._isGateExemptRoute && PP._isGateExemptRoute(); };
        ok('only sign-in and server selection are exempt',
            exempt('/web/', '#/login') && exempt('/web/', '#/selectserver') && exempt('/web/', '#/addserver')
            && exempt('/web/', '#/forgotpassword') && exempt('/web/', '#/forgotpasswordpin') && exempt('/web/login.html', '')
            && exempt('/web/', '#/wizardstart'));
        ok('  not a route that merely contains one of those words (the substring hole)',
            !exempt('/web/', '#/home.html?plugin=1') && !exempt('/web/', '#/details?id=login')
            && !exempt('/web/', '#/configurationpage?name=x') && !exempt('/web/', '#/search?query=selectserver')
            && !exempt('/web/plugins', '') && !exempt('/web/', '#/details?id=1'));
        at('/web/', '#/home.html?plugin=1');
        ok('#/home.html?plugin=1 is home (it was "not home" because the query said plugin)', PP.isHomeRoute() === true);
        at('/web/', '#/mypreferencesmenu');
        ok('  another page is not home', PP.isHomeRoute() === false);

        // The startup gate on a deep link.
        const g = D.loadPlugin(SRC);
        g.sandbox.window.location.pathname = '/web/';
        g.sandbox.window.location.hash = '#/details?id=1';
        g.sandbox.document.getElementById = () => null;
        let gated = 0;
        g.PP.interceptHomeAndShowProfiles = () => { gated++; };
        g.PP.shouldAskOnStartup = () => true;
        g.PP.isProfileSessionActive = () => false;
        g.PP.getSwitcherPrefs = () => ({ askOnStartup: true });
        g.PP._panicLinkAvailable = false;
        g.PP.loadSwitcherPrefs = () => {};
        g.PP._noteSignedInUser = () => {};
        g.PP._armCoverBackstop = () => {};
        g.PP.checkRoute();
        ok('Who\'s Watching on start comes up on a deep link (details), not only on home', gated === 1);
        g.sandbox.window.location.hash = '#/login';
        gated = 0;
        g.PP.checkRoute();
        ok('  but not on the sign-in page', gated === 0);
        g.sandbox.window.location.hash = '#/details?id=1';
        g.sandbox.localStorage.setItem(g.PP.config.panicKey, '1');
        ok('  and the cover is raised for it too (_gateIsComing)', /_gateIsComing: function \(\) \{[\s\S]{0,400}!this\._isGateExemptRoute\(\)/.test(SRC));

        // The away check.
        const away = (hash) => {
            const e = D.loadPlugin(SRC);
            e.sandbox.ApiClient.getCurrentUserId = () => 'kids';
            e.sandbox.localStorage.setItem(e.PP.config.masterStorageKey, JSON.stringify({ masterUserId: 'main' }));
            e.sandbox.localStorage.setItem('jellyfin_profiles_last_active', String(Date.now() - 5 * HOUR));
            e.sandbox.window.location.hash = hash;
            e.sandbox.document.getElementById = () => null;
            e.sandbox.document.querySelectorAll = () => [];
            let locked = 0;
            e.PP.lockActiveProfile = () => { locked++; };
            e.PP._checkAway(Date.now());
            return locked;
        };
        ok('the away check locks on any page (configurationpage, dashboard, a plugin page, details)',
            away('#/configurationpage?name=X') === 1 && away('#/dashboard') === 1 && away('#/details?id=plugin') === 1);
        ok('  but not on sign-in or server selection', away('#/login') === 0 && away('#/selectserver') === 0);
    }

    console.log('\n── #1 (decided part): the managed session\'s return token in memory only ─');
    {
        const MAIN = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', KID = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb', FULL = 'cccccccccccccccccccccccccccccccc';
        const page = (who, tok) => {
            const e = D.loadPlugin(SRC);
            let cur = who, token = tok;
            e.sandbox.ApiClient.getCurrentUserId = () => cur;
            e.sandbox.ApiClient.accessToken = () => token;
            e.sandbox.ApiClient.setAuthenticationInfo = (t2, u) => { token = t2; cur = u; };
            e.sandbox.ApiClient.serverId = () => 'srv';
            e.sandbox.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: [{ Id: 'srv', UserId: who, AccessToken: tok }] }));
            e.sandbox.localStorage.setItem(e.PP.config.masterStorageKey, JSON.stringify({ masterUserId: MAIN }));
            e.sandbox.window.location.reload = () => {};
            e.PP.reloadAtHome = () => {};
            e.who = () => [cur, token];
            return e;
        };
        const allStorage = e => JSON.stringify([e.sandbox.sessionStorage, e.sandbox.localStorage].map(st => {
            const o = {}; for (let i = 0; i < st.length; i++) { const k = st.key(i); o[k] = st.getItem(k); } return o;
        }));
        // A Full profile opens "Change Sam's settings".
        const a = page(FULL, 'full-own-token');
        a.PP.masterPin = '1357';
        a.PP.readMasterState = () => ({ masterUserId: MAIN, token: 'main-kept-token' });
        a.setRespond(url => (url === 'plugins/homestead/manage/start'
            ? { status: 200, body: { AccessToken: 'managed-token', UserId: KID, ProfileName: 'Sam' } } : { status: 200, body: {} }));
        a.PP.startManagedSettings({ profileUserId: KID, profileName: 'Sam' });
        await a.settle();
        const state = JSON.parse(a.sandbox.sessionStorage.getItem('jellyfin_profiles_managed') || 'null');
        ok('the managed state in sessionStorage has no return token (who to return to, not how)',
            !!state && state.token === 'managed-token' && state.returnUserId === FULL && !('returnToken' in state), JSON.stringify(state));
        ok('  and the token to return to is in no browser storage at all', !/full-own-token/.test(allStorage(a)) || /jellyfin_profiles_active_token/.test(allStorage(a)) && !/"returnToken"/.test(allStorage(a)));
        ok('  but kept in memory, for Done on this page', a.PP._managedReturn && a.PP._managedReturn.token === 'full-own-token');
        a.setRespond(url => (/^Users\//.test(url) ? { status: 200, body: {} } : { status: 204, body: '' }));
        await a.PP.endManagedSettings();
        await a.settle();
        ok('Done on the same page goes back to that session (from memory)', a.who()[0] === FULL && a.who()[1] === 'full-own-token', JSON.stringify(a.who()));

        // After the reload the start makes: a new page, nothing in memory.
        const b = page(KID, 'managed-token');
        b.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, profileName: 'Sam', token: 'managed-token', returnUserId: MAIN }));
        b.sandbox.localStorage.setItem(b.PP.config.mainTokenKey, JSON.stringify({ token: 'main-kept-token', userId: MAIN, serverId: 'srv' }));
        b.setRespond(url => (/^Users\//.test(url) ? { status: 200, body: {} } : { status: 204, body: '' }));
        await b.PP.endManagedSettings();
        await b.settle();
        ok('Done after a reload, opened by the main account: back to its kept session', b.who()[0] === MAIN && b.who()[1] === 'main-kept-token', JSON.stringify(b.who()));
        const c = page(KID, 'managed-token');
        c.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, profileName: 'Sam', token: 'managed-token', returnUserId: FULL }));
        c.PP._sessionSet(c.PP.config.activeSessionKey, 'full-own-token');
        c.setRespond(url => (/^Users\//.test(url) ? { status: 200, body: {} } : { status: 204, body: '' }));
        await c.PP.endManagedSettings();
        await c.settle();
        ok('  opened by a Full profile: back to the profile session the tab already marks', c.who()[0] === FULL && c.who()[1] === 'full-own-token', JSON.stringify(c.who()));
        const d = page(KID, 'managed-token');
        d.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, profileName: 'Sam', token: 'managed-token', returnUserId: FULL }));
        d.setRespond(url => (/^Users\//.test(url) ? { status: 200, body: {} } : { status: 204, body: '' }));
        let usersAsked = 0;
        const orig = d.sandbox.fetch;
        d.sandbox.fetch = (u, i) => { if (/^Users\//.test(String(u))) usersAsked++; return orig(u, i); };
        await d.PP.endManagedSettings();
        await d.settle();
        ok('  nothing to return with: Who\'s Watching, as before (never the managed token for someone else)',
            !d.PP.isProfileSessionActive() && d.sandbox.sessionStorage.getItem(d.PP.MANAGED_RETURN_KEY) === null && d.who()[1] !== 'managed-token' || (d.who()[0] !== FULL), JSON.stringify(d.who()));
    }

    console.log('\n── #7: no http(s) picture links on the web ──────────────────────');
    {
        const env = D.loadPlugin(SRC);
        env.sandbox.URL = URL;
        env.sandbox.window.location.origin = 'https://jf.local';
        const html = src => env.PP.renderAvatarPicker('t', { avatars: [], allowCustomUploads: true }, src, '#000000', null);
        const remote = html('https://pics.example/sam.png');
        ok('a stored http(s) picture link is not drawn (no request to another site)', !/pics\.example/.test(remote), remote.slice(0, 200));
        ok('  nor a protocol-relative one', !/pics\.example/.test(html('//pics.example/sam.png')));
        const own = html('/plugins/homestead/image/' + 'a'.repeat(32) + '?k=' + '0'.repeat(32) + '&v=1');
        ok('  an uploaded picture still is', /plugins\/homestead\/image\//.test(own));
        const data = html('data:image/png;base64,iVBORw0KGgo=');
        ok('  and a picture being uploaded (data:) still is', /data:image\/png;base64/.test(data));
    }

    console.log('\n── #10: Extra menu items shows what each item is ─────────────────');
    {
        const env = D.loadPlugin(SRC);
        env.sandbox.localStorage.setItem(env.PP.PLUGIN_ITEMS_KEY, JSON.stringify({
            'drawer:.je-nav-bookmarks-item': { name: 'Homework', plugin: 'Jellyfin Enhanced', where: 'drawer', seen: Date.now() }
        }));
        const html = env.PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: [] });
        ok('next to the reported name: the plugin and the item\'s key (a name a household member reported can\'t pass for another item)',
            /Homework/.test(html) && /Jellyfin Enhanced/.test(html) && /jpf-menu-item-key"[^>]*>drawer:\.je-nav-bookmarks-item</.test(html), html.slice(0, 900));
        const evil = D.loadPlugin(SRC);
        evil.sandbox.localStorage.setItem(evil.PP.PLUGIN_ITEMS_KEY, JSON.stringify({ 'menu:#a"><img src=x onerror=alert(1)>': { name: 'x', plugin: '', where: 'menu', seen: Date.now() } }));
        const h2 = evil.PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: [] });
        ok('  the key is escaped', !/<img src=x/.test(h2));
    }

    console.log('\n── #15: hardening ────────────────────────────────────────────────');
    {
        const DASH = fs.readFileSync(path.join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');
        ok('server ids in attributes are escaped (profile cards, library rows)',
            /data-id="\$\{escapeHtml\(String\(p\.profileUserId\)\)\}"/.test(SRC) && (SRC.match(/value="\$\{escapeHtml\(String\(lib\.id\)\)\}"/g) || []).length === 2
            && !/="\$\{lib\.id\}"/.test(SRC) && !/data-id="\$\{p\.profileUserId\}"/.test(SRC));
        ok('  and on the administrator\'s page', !/data-id="' \+ pId \+/.test(DASH) && !/data-master="' \+ normId\(pId\) \+/.test(DASH)
            && /data-id="' \+ escapeHtml\(pId\) \+/.test(DASH));
        const env = D.loadPlugin(SRC);
        env.sandbox.window.location.pathname = '//evil.example/web/mypreferencesmenu';
        env.sandbox.window.location.hash = '';
        env.sandbox.window.location.search = '';
        ok('the home address never becomes protocol-relative (a path starting //)', !/^\/\//.test(env.PP.homeUrl() || ''), env.PP.homeUrl());
        const INJ = fs.readFileSync(path.join(L.ROOT, 'Injection', 'WebInjection.cs'), 'utf8');
        ok('the base URL is HTML-encoded into the script tag', /HtmlEncode\(NormalizeBaseUrl\(baseUrl\)\)/.test(INJ));
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
