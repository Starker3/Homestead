// The main account's kept session (owner, 7 Dec; Homestead 1.1.0).
//
// Switching works as in the Starkfin apps: once the household's main account has signed in
// on this browser, its session is kept, and while a profile is in use Who's Watching lists
// and switches with it. Checked here, against the real client with a stub page and server:
//   - kept when the session in use is the household's main account, and only then;
//   - used for the list and for /switch while a profile is in use; Manage and Add offered;
//   - not ended when a profile is opened; a profile left for another profile is ended;
//   - switching to the main account keeps the new main session and ends the old one;
//   - forgotten (and ended on the server) on sign-out, forgotten when the server rejects it
//     (the 1.0.5 picker then), ignored for another server or another household;
//   - with none kept, a profile session has the 1.0.5 picker.
//
//   node tests/js/mainsession.js [path/to/profiles.js]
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

const MAIN = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
const KIDS = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
const TEEN = 'cccccccccccccccccccccccccccccccc';
const LIST = [
    { ProfileUserId: MAIN, ProfileName: 'Alex', IsMaster: true, RequiresPin: true, CanOpen: true, MasterUserId: MAIN },
    { ProfileUserId: KIDS, ProfileName: 'Ruby', IsMaster: false, RequiresPin: false, CanOpen: true, MasterUserId: MAIN },
    { ProfileUserId: TEEN, ProfileName: 'Sam', IsMaster: false, RequiresPin: true, CanOpen: true, MasterUserId: MAIN }
];

function setup(opts) {
    const env = D.loadPlugin(SRC);
    const { PP, sandbox } = env;
    const me = { id: opts.user, token: opts.token };
    sandbox.ApiClient.getCurrentUserId = () => me.id;
    sandbox.ApiClient.accessToken = () => me.token;
    sandbox.ApiClient.serverId = () => opts.server || 'srv1';
    sandbox.ApiClient.setAuthenticationInfo = (t, u) => { me.token = t; me.id = u; };
    env.me = me;
    if (opts.household !== false) sandbox.localStorage.setItem(PP.config.masterStorageKey, JSON.stringify({ masterUserId: MAIN }));
    if (opts.kept) sandbox.localStorage.setItem(PP.config.mainTokenKey, JSON.stringify(opts.kept));
    PP.showProfileOverlay = (list) => { env.shown = list; };
    PP.updateStoredCredentials = () => true;
    PP.setSwitchBusy = () => {};
    PP._captureLeavingBackground = () => '#101010';
    PP._holdCoverForSwitch = () => {};
    PP.reloadAtHome = () => { env.reloaded = true; };
    env.setRespond((url, body) => {
        if (/plugins\/homestead\/list/.test(url)) return { status: env.listStatus || 200, body: LIST };
        if (/plugins\/homestead\/switch/.test(url)) return { status: 200, body: { ActiveProfileToken: 'new-' + body.profileId, JellyfinUserId: body.profileId } };
        return { status: 204, body: {} };
    });
    // fetch with headers: record the token each call used.
    const inner = sandbox.fetch;
    sandbox.fetch = (url, init) => {
        const auth = init && init.headers ? (init.headers['X-Emby-Authorization'] || init.headers.Authorization || init.headers['X-Emby-Token'] || JSON.stringify(init.headers)) : '';
        env.calls = env.calls || [];
        env.calls.push({ url: String(url), auth: String(auth) });
        return inner(url, init);
    };
    env.kept = () => JSON.parse(sandbox.localStorage.getItem(PP.config.mainTokenKey) || 'null');
    env.usedToken = (re) => (env.calls || []).filter(c => re.test(c.url)).map(c => c.auth);
    return env;
}

(async () => {
    console.log('\n── Kept when the main account is signed in ─────────────────────');
    {
        const env = setup({ user: MAIN, token: 'main-1' });
        env.PP.fetchAndRenderProfiles(env.sandbox.ApiClient, MAIN, 'main-1', true);
        await env.settle();
        const k = env.kept();
        ok('the main account\'s session is kept for this server', !!k && k.token === 'main-1' && k.userId === MAIN && k.serverId === 'srv1', JSON.stringify(k));
    }
    {
        const env = setup({ user: KIDS, token: 'kids-1' });
        env.PP.fetchAndRenderProfiles(env.sandbox.ApiClient, MAIN, 'kids-1', true);
        await env.settle();
        ok('a profile\'s session is never kept as the main\'s', env.kept() === null);
        ok('with none kept, a profile acts as before: no Manage, no Add', env.PP.canActAsMain() === false);
        ok('and the list is asked for with its own session', env.PP.readMasterState().token === 'kids-1');
    }

    console.log('\n── Used while a profile is in use ──────────────────────────────');
    {
        const env = setup({ user: KIDS, token: 'kids-1', kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        ok('the kept session is the one Homestead acts with', env.PP.readMasterState().token === 'main-1');
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([
            { profileUserId: MAIN, isMaster: true }, { profileUserId: KIDS, isMaster: false, profileType: 'Full' }]));
        ok('a Full profile is offered Manage Profiles and Add profile', env.PP.canActAsMain() === true);
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([
            { profileUserId: MAIN, isMaster: true }, { profileUserId: KIDS, isMaster: false, profileType: 'Restricted' }]));
        ok('a Restricted one is not (owner, 7 Dec)', env.PP.canActAsMain() === false);
        env.PP.interceptHomeAndShowProfiles();
        await env.settle();
        ok('Who\'s Watching is listed with it', env.usedToken(/homestead\/list/).some(a => /main-1/.test(a)), env.usedToken(/homestead\/list/).join(' | '));

        env.PP.currentProfiles = env.PP.normalizeProfiles(LIST);
        env.PP.executeProfileSwitch(TEEN, '1234', () => {});
        await env.settle();
        ok('/switch goes with the kept main session, and the profile\'s PIN', env.usedToken(/homestead\/switch/).some(a => /main-1/.test(a))
            && env.posts.some(p => /homestead\/switch/.test(p.url) && p.body.pin === '1234'));
        const logouts = env.usedToken(/Sessions\/Logout/);
        ok('the profile left behind is signed out', logouts.some(a => /kids-1/.test(a)), logouts.join(' | '));
        ok('the main account\'s session is not', !logouts.some(a => /main-1/.test(a)));
        ok('and is still kept', env.kept() && env.kept().token === 'main-1');
    }
    {
        const env = setup({ user: MAIN, token: 'main-1' });
        env.PP.fetchAndRenderProfiles(env.sandbox.ApiClient, MAIN, 'main-1', true);
        await env.settle();
        env.PP.currentProfiles = env.PP.normalizeProfiles(LIST);
        env.PP.executeProfileSwitch(KIDS, null, () => {});
        await env.settle();
        ok('opening a profile from the main account keeps the main session alive',
            !env.usedToken(/Sessions\/Logout/).some(a => /main-1/.test(a)) && env.kept().token === 'main-1');
    }
    {
        const env = setup({ user: KIDS, token: 'kids-1', kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        env.PP.currentProfiles = env.PP.normalizeProfiles(LIST);
        env.PP.executeProfileSwitch(MAIN, '1111', () => {});
        await env.settle();
        ok('back to the main account: /switch with the household PIN',
            env.posts.some(p => /homestead\/switch/.test(p.url) && p.body.profileId === MAIN && p.body.pin === '1111'));
        ok('its new session is kept in place of the old one', env.kept() && env.kept().token === 'new-' + MAIN, JSON.stringify(env.kept()));
        const logouts = env.usedToken(/Sessions\/Logout/);
        // 1.1.3: the old main session is on this device, and /switch ended the
        // main account's sessions here already (SameDeviceSessions); signing it out again was a 401.
        ok('the profile\'s session is signed out; the old main one isn\'t again (the server ended it on this device)',
            logouts.some(a => /kids-1/.test(a)) && !logouts.some(a => /main-1/.test(a)), logouts.join(' | '));
    }

    console.log('\n── Forgotten ───────────────────────────────────────────────────');
    {
        const env = setup({ user: KIDS, token: 'kids-1', kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        env.listStatus = 401;
        let attempts = 0;
        env.setRespond((url) => {
            if (/homestead\/list/.test(url)) { attempts++; return attempts === 1 ? { status: 401, body: '' } : { status: 200, body: LIST.map(p => Object.assign({}, p, { CanOpen: p.ProfileUserId === KIDS })) }; }
            return { status: 204, body: {} };
        });
        env.PP.interceptHomeAndShowProfiles();
        for (let i = 0; i < 4; i++) await env.settle();
        ok('rejected by the server: forgotten', env.kept() === null);
        ok('and listed again with the profile\'s own session (the 1.0.5 picker)', attempts === 2 && env.usedToken(/homestead\/list/).slice(-1)[0].includes('kids-1'));
    }
    {
        const env = setup({ user: KIDS, token: 'kids-1', kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        env.PP.evaluateFloatingBubbleVisibility('signin');
        await env.settle();
        ok('sign-out: forgotten', env.kept() === null);
        ok('and signed out on the server too', env.usedToken(/Sessions\/Logout/).some(a => /main-1/.test(a)));
    }
    {
        // 1.1.5 main, a profile, then the main account again: its new session
        // is the kept one and the one in use. Jellyfin's Sign Out ends it; Homestead doesn't again.
        const env = setup({ user: MAIN, token: 'main-2', kept: { serverId: 'srv1', userId: MAIN, token: 'main-2' } });
        env.PP.evaluateFloatingBubbleVisibility('home');
        env.PP.evaluateFloatingBubbleVisibility('signin');
        await env.settle();
        ok('sign-out of the main account in use: forgotten, not signed out twice (no 401)', env.kept() === null
            && !env.usedToken(/Sessions\/Logout/).some(a => /main-2/.test(a)), env.usedToken(/Sessions\/Logout/).join(' | '));
    }
    {
        const env = setup({ user: KIDS, token: 'kids-1', server: 'srv2', kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        ok('another server\'s kept session is not used', env.PP.readMasterState().token === 'kids-1' && !env.PP.canActAsMain());
    }
    {
        const env = setup({ user: KIDS, token: 'kids-1', kept: { serverId: 'srv1', userId: 'dddddddddddddddddddddddddddddddd', token: 'other-main' } });
        ok('another household\'s is not either', env.PP.readMasterState().token === 'kids-1');
        const env2 = setup({ user: 'dddddddddddddddddddddddddddddddd', token: 'other-main-2', household: false,
            kept: { serverId: 'srv1', userId: MAIN, token: 'main-1' } });
        env2.sandbox.localStorage.setItem(env2.PP.config.masterStorageKey, JSON.stringify({ masterUserId: 'dddddddddddddddddddddddddddddddd' }));
        const list2 = [{ ProfileUserId: 'dddddddddddddddddddddddddddddddd', ProfileName: 'Sam', IsMaster: true, CanOpen: true, MasterUserId: 'dddddddddddddddddddddddddddddddd' }];
        env2.setRespond(() => ({ status: 200, body: list2 }));
        env2.PP.fetchAndRenderProfiles(env2.sandbox.ApiClient, 'dddddddddddddddddddddddddddddddd', 'other-main-2', true);
        await env2.settle();
        ok('a different main account signing in replaces it', env2.kept() && env2.kept().token === 'other-main-2');
    }

    console.log('\n── Jellyfin\'s password section (sign-in guard, owner 7 Dec) ───────────────');
    {
        const cached = JSON.stringify([{ profileUserId: MAIN, isMaster: true }, { profileUserId: KIDS, isMaster: false }]);
        const asKids = setup({ user: KIDS, token: 'kids-1' });
        asKids.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', cached);
        // The class that hides it is set from householdRole (role full or restricted).
        const isProfile = e => ['full', 'restricted'].indexOf(e.PP.householdRole()) !== -1;
        ok('a household profile is recognised as one', isProfile(asKids));
        const asMain = setup({ user: MAIN, token: 'main-1' });
        asMain.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', cached);
        ok('the main account is not', !isProfile(asMain));
        const loner = setup({ user: 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee', token: 'x', household: false });
        ok('nor is an account outside any household', !isProfile(loner));
        ok('  and that class is what the script sets', /root\.classList\.toggle\('jpf-household-profile', role === 'full' \|\| role === 'restricted'\)/.test(SRC));
        const css = L.extractCss();
        ok('the stylesheet hides the password section for a household profile only',
            /html\.jpf-household-profile \.updatePasswordForm,\s*html\.jpf-household-profile \.passwordSection \{\s*display: none !important;/.test(css));
    }

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    process.exit(fails.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
