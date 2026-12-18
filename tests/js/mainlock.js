// Homestead 1.1.11: the web side of the main-account lock (the owner's
// option a). The server locks the browser's main-account session when a profile is opened from
// it (tests/cs/mainlock); the web locks it again when it goes back to a profile session, and
// Done from "Change <name>'s settings" never puts a locked session back in use.
//
//   node tests/js/mainlock.js
'use strict';
const L = require('./_lib');
const D = require('./_stubdom');
const SRC = L.readProfiles();

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}

const MAIN = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa', KID = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
function page(who, token, opts) {
    const e = D.loadPlugin(SRC);
    const o = opts || {};
    e.sandbox.ApiClient.getCurrentUserId = () => who;
    e.sandbox.ApiClient.accessToken = () => token;
    e.sandbox.ApiClient.serverId = () => 'srv';
    e.sandbox.localStorage.setItem(e.PP.config.masterStorageKey, JSON.stringify({ masterUserId: MAIN }));
    if (o.kept !== false) e.sandbox.localStorage.setItem(e.PP.config.mainTokenKey, JSON.stringify({ token: 'main-kept', userId: MAIN, serverId: 'srv' }));
    if (o.profileActive) e.PP._sessionSet(e.PP.config.activeSessionKey, token);
    e.locks = () => e.posts.filter(r => /homestead\/lock$/.test(r.url));
    return e;
}

(async () => {
    console.log('\n── The web locks the main session again when a profile is back in use ─');
    {
        const a = page(KID, 'kid-token', { profileActive: true });
        a.PP.removeProfileOverlay();
        await a.settle();
        const sent = a.locks();
        ok('closing Who\'s Watching back into a profile session asks the server to lock the kept main session',
            sent.length === 1 && /main-kept/.test(JSON.stringify(sent[0].init.headers || {})), JSON.stringify(sent.map(s => s.init.headers)));
        const b = page(MAIN, 'main-kept', { profileActive: true });
        b.PP.removeProfileOverlay();
        ok('  not when the main account is the session in use', b.locks().length === 0);
        const c = page(KID, 'managed-token', { profileActive: true });
        c.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, token: 'managed-token', returnUserId: MAIN }));
        c.PP._managedRaw = undefined;
        c.PP.removeProfileOverlay();
        ok('  nor in "Change <name>\'s settings" (Done goes back to the main session without a PIN, as the owner decided)', c.locks().length === 0);
        const d = page(KID, 'kid-token', { profileActive: true, kept: false });
        d.PP.removeProfileOverlay();
        ok('  nor with no kept main session (a browser where the main account never signed in)', d.locks().length === 0);
        const r = page(KID, 'kid-token', { profileActive: true });
        r.PP._reloading = true;
        r.PP.removeProfileOverlay();
        ok('  nor while the page is reloading into another session (a switch)', r.locks().length === 0);
        const l = page(KID, 'kid-token', { profileActive: true });
        l.PP._relockOnLoad();
        l.PP._relockOnLoad();
        await l.settle();
        ok('a page loaded in a profile session locks it once (a reload after unlocking)', l.locks().length === 1);
        ok('  on the route check, once per page', /this\._relockOnLoad\(\);/.test(SRC));
    }

    console.log('\n── Done never puts a locked session back in use ─────────────────');
    {
        const e = page(KID, 'managed-token');
        let cur = KID, tok = 'managed-token';
        e.sandbox.ApiClient.getCurrentUserId = () => cur;
        e.sandbox.ApiClient.accessToken = () => tok;
        e.sandbox.ApiClient.setAuthenticationInfo = (t, u) => { tok = t; cur = u; };
        e.sandbox.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: [{ Id: 'srv', UserId: KID, AccessToken: 'managed-token' }] }));
        e.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, token: 'managed-token', returnUserId: MAIN }));
        e.PP.reloadAtHome = () => {};
        e.setRespond(url => (/^Users\//.test(url) ? { status: 403, body: 'locked' } : { status: 204, body: '' }));
        // The header the server sends with that 403.
        const realFetch = e.sandbox.fetch;
        e.sandbox.fetch = (u, i) => realFetch(u, i).then(res => (/^Users\//.test(String(u))
            ? Object.assign(res, { headers: { get: n => (/x-homestead-refusal/i.test(n) ? 'main-session-locked' : null) } }) : res));
        await e.PP.endManagedSettings();
        await e.settle();
        const creds = JSON.parse(e.sandbox.localStorage.getItem('jellyfin_credentials'));
        ok('the main session is locked (the managed session outlived its window): the page isn\'t signed in with it',
            creds.Servers[0].AccessToken !== 'main-kept' && tok !== 'main-kept', JSON.stringify([creds.Servers[0].AccessToken, tok]));
        ok('  and no session is marked in use (Who\'s Watching or sign-in, as when it can\'t be restored)', !e.PP.isProfileSessionActive());
    }

    console.log('\n── 1.1.13: found on staging, end to end ──────────────────────────');
    {
        // Edit Profile from a Full profile's session: the forms were warmed with the locked main
        // session before the PIN, and its 403 sentence was cached as the list of libraries.
        const w = page('cccccccccccccccccccccccccccccccc', 'full-token', { profileActive: true });
        w.PP.readMasterState = () => ({ masterUserId: MAIN, token: 'main-kept' });
        w.PP.canActAsMain = () => true;
        w.PP.isSignedInAsMaster = () => false;
        w.PP.renderOverlayContent = () => {};
        try { w.PP.showProfileOverlay([]); } catch (e) { /* the stub page draws nothing */ }
        await w.settle();
        ok('Who\'s Watching from a profile session doesn\'t warm the forms with the locked main session',
            !w.posts.some(r => /homestead\/libraries/.test(r.url)), JSON.stringify(w.posts.map(r => r.url)));
        const f = page(MAIN, 'main-kept');
        f.setRespond(url => (/homestead\/libraries/.test(url) ? { status: 403, body: 'locked' } : { status: 200, body: [] }));
        let failed = false;
        await f.PP.fetchSharedFormData(f.sandbox.ApiClient, { masterUserId: MAIN, token: 'main-kept' }).catch(() => { failed = true; });
        ok('a refused libraries list fails the forms (and isn\'t cached), not "a list"', failed && f.PP._sharedForm === null);
        // Reopening Manage Profiles after going back to the profile: the PIN is asked again.
        const r = page(KID, 'kid-token', { profileActive: true });
        r.PP.masterPin = '1111';
        r.PP.isManageMode = true;
        r.PP.removeProfileOverlay();
        ok('locking again forgets the household PIN typed for Manage Profiles, and leaves Manage mode',
            r.PP.masterPin === null && r.PP.isManageMode === false && r.locks().length === 1);
        // Done's landing keeps the PIN's unlocked window.
        const d = page(KID, 'kid-token', { profileActive: true });
        d.sandbox.sessionStorage.setItem(d.PP.MANAGED_RETURN_KEY, JSON.stringify({ profileId: KID, userId: MAIN, at: Date.now() }));
        d.PP._relockOnLoad();
        d.sandbox.sessionStorage.removeItem(d.PP.MANAGED_RETURN_KEY);
        d.PP._relockOnLoad();
        await d.settle();
        ok('the page Done reloads into doesn\'t lock on load (Edit Profile opens there), even after the landing ends',
            d.locks().length === 0 && d.PP._relockedOnLoad === true);
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
