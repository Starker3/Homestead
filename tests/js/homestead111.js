// Homestead 1.1.1 on the web: the account as its household knows it,
// the Restricted view, Choose a picture (me/picture), and "Change Kids' settings" (start,
// the bar's state, Done).
//
// Runs the real profiles.js against the stub DOM and reads what it stored and sent. The
// pages themselves are driven on staging (docs/plans/2026-12-07-homestead-111.md).
//
//   node tests/js/homestead111.js [path/to/profiles.js]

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
const KID = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
const FULL = 'cccccccccccccccccccccccccccccccc';
const LIST = [
    { profileUserId: MAIN, profileName: 'Alex', isMaster: true, profileType: 'Full', hasPin: true, avatarColor: '#5A54D6',
      profileImage: '/Users/' + MAIN + '/Images/Primary?tag=t1' },
    { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted', hasPin: false, avatarColor: '#F97316',
      profileImage: '/plugins/homestead/image/' + KID + '?k=' + '0'.repeat(32) + '&v=1' },
    { profileUserId: FULL, profileName: 'Maya', isMaster: false, profileType: 'Full', hasPin: true }
];

function setup(userId, token) {
    const env = D.loadPlugin(SRC);
    const s = env.sandbox;
    s.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(LIST));
    s.ApiClient.getCurrentUserId = () => userId;
    s.ApiClient.accessToken = () => token;
    s.ApiClient.setAuthenticationInfo = (tok, uid) => { s.ApiClient.accessToken = () => tok; s.ApiClient.getCurrentUserId = () => uid; };
    s.window.location.reload = () => { env.reloaded = (env.reloaded || 0) + 1; };
    env.PP.reloadAtHome = () => { env.home = (env.home || 0) + 1; };
    s.localStorage.setItem('jellyfin_credentials', JSON.stringify({ Servers: [{ Id: 'srv', UserId: userId, AccessToken: token }] }));
    s.ApiClient.serverId = () => 'srv';
    env.PP.readMasterState = () => ({ masterUserId: MAIN, token: 'main-token' });
    return env;
}

(async () => {
    console.log('\n── The account as its household knows it ───────────────────────');
    {
        const env = setup(KID, 'kid-token');
        const a = env.PP._currentAccount();
        ok('a profile is shown by its profile name, never its hidden account name', a && a.name === 'Sam');
        ok('with its Homestead picture', a && /^\/plugins\/homestead\/image\//.test(a.picture));
        ok('and its role, from its type', a && a.role === 'restricted');
        ok('and its PIN, for the read-only row', a && a.hasPin === false);
        const main = setup(MAIN, 'main-token').PP._currentAccount();
        ok('the main account, with its Jellyfin picture when Homestead has none', main && main.role === 'main' && /^\/Users\//.test(main.picture));
        const loner = setup('dddddddddddddddddddddddddddddddd', 'x').PP._currentAccount();
        ok('an account outside the household gets nothing added', loner === null);
    }

    console.log('\n── After a reload ─────────────────────────────────────────────────');
    {
        const env = setup(KID, 'kid-token');
        env.sandbox.ApiClient.getCurrentUserId = () => '';
        env.PP.syncHomesteadPages('#/mypreferencesmenu');
        ok('nobody signed in yet: no account', !env.PP._homesteadAccount);
        env.sandbox.ApiClient.getCurrentUserId = () => KID;
        env.PP.syncHomesteadPages('#/mypreferencesmenu');
        ok('the profile is read once the signed-in user arrives, on the same page', env.PP._homesteadAccount && env.PP._homesteadAccount.name === 'Sam');
    }

    console.log('\n── The Restricted view ──────────────────────────────────────────');
    {
        ok('a Restricted profile is in the Restricted view', setup(KID, 'kid-token').PP.isRestrictedView() === true);
        ok('a Full profile is not', setup(FULL, 'full-token').PP.isRestrictedView() === false);
        ok('nor the main account', setup(MAIN, 'main-token').PP.isRestrictedView() === false);
        const env = setup(KID, 'managed-token');
        env.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, profileName: 'Sam', token: 'managed-token', returnUserId: MAIN, returnToken: 'main-token' }));
        ok('a managed session of the profile ("Change Kids\' settings") is not', env.PP.isRestrictedView() === false);
        const own = setup(KID, 'kid-own-token');
        own.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, token: 'managed-token' }));
        ok('the profile\'s own session, with a managed one on record for another token, still is', own.PP.isRestrictedView() === true);
    }

    console.log('\n── Picture URLs ──────────────────────────────────────────────────');
    {
        // safeImageSrc and thumbSrc are module functions; reach them through avatarInner's output.
        const env = setup(MAIN, 'main-token');
        let html = '';
        env.PP.renderAvatarPicker && (html = env.PP.renderAvatarPicker('t', { avatars: [], allowCustomUploads: false }, '/Users/' + MAIN + '/Images/Primary?tag=t1', '#000000', null));
        ok('Jellyfin\'s picture address is drawn, through the server address, as a thumbnail',
            /<img src="\/?Users\/a{32}\/Images\/Primary\?tag=t1&amp;fillHeight=256&amp;fillWidth=256&amp;quality=90"/.test(html), html.slice(0, 300));
        const evil = env.PP.renderAvatarPicker('t', { avatars: [], allowCustomUploads: false }, '/Users/' + MAIN + '/Images/Primary?tag="><script>', '#000000', null);
        ok('but nothing else under /Users/', !/<script>/.test(evil) && !/<img src="\/?Users/.test(evil));
    }

    console.log('\n── Choose a picture (me/picture) ─────────────────────────────────');
    {
        const env = setup(KID, 'kid-token');
        env.setRespond(url => url === 'plugins/homestead/me/picture'
            ? { status: 200, body: { ProfileImage: '/plugins/homestead/image/' + KID + '?k=' + '1'.repeat(32) + '&v=2' } }
            : { status: 200, body: {} });
        await env.PP._saveOwnPicture({ libraryId: 'starter-fox', image: '/plugins/homestead/avatars/starter-fox' });
        await env.settle();
        const sent = env.posts.filter(p => p.url === 'plugins/homestead/me/picture');
        ok('a built-in avatar is sent by its id, so the server stores the PNG byte for byte',
            sent.length === 1 && sent[0].body.AvatarLibraryId === 'starter-fox' && !('ProfileImage' in sent[0].body), JSON.stringify(sent.map(s => s.body)));
        ok('with the profile\'s own token (no household PIN)', sent.length === 1 && /kid-token/.test(JSON.stringify(sent[0].init.headers)));
        const list = JSON.parse(env.sandbox.localStorage.getItem('jellyfin_profiles_cached_list'));
        ok('the new picture is remembered for the header and the menu', list.find(p => p.profileUserId === KID).profileImage.indexOf('k=' + '1'.repeat(32)) !== -1);

        env.posts.length = 0;
        await env.PP._saveOwnPicture({ libraryId: null, image: 'data:image/png;base64,iVBORw0KGgo=', thumb: 'data:image/png;base64,iVBORw0KGgo=' });
        await env.settle();
        const up = env.posts.filter(p => p.url === 'plugins/homestead/me/picture');
        ok('an upload is sent as the picture and its thumbnail', up.length === 1 && /^data:image\/png/.test(up[0].body.ProfileImage) && /^data:image\/png/.test(up[0].body.ProfileImageThumb));
    }

    console.log('\n── Change Kids\' settings ─────────────────────────────────────────');
    {
        const env = setup(MAIN, 'main-token');
        env.PP.masterPin = '1357';
        env.setRespond(url => url === 'plugins/homestead/manage/start'
            ? { status: 200, body: { AccessToken: 'managed-token', UserId: KID, ProfileName: 'Sam', IdleMinutes: 15 } }
            : { status: 200, body: {} });
        env.PP.startManagedSettings({ profileUserId: KID, profileName: 'Sam' });
        await env.settle();
        const start = env.posts.filter(p => p.url === 'plugins/homestead/manage/start');
        ok('it asks the server with the profile and the household PIN typed for Manage Profiles',
            start.length === 1 && start[0].body.ProfileId === KID && start[0].body.HouseholdPin === '1357', JSON.stringify(start.map(s => s.body)));
        ok('with the main account\'s kept session', start.length === 1 && /main-token/.test(JSON.stringify(start[0].init.headers)));
        const state = JSON.parse(env.sandbox.sessionStorage.getItem('jellyfin_profiles_managed') || 'null');
        ok('the managed session and who to return to are kept for this tab only (sessionStorage); 1.1.10: not the token to return with',
            state && state.token === 'managed-token' && state.profileId === KID && !('returnToken' in state) && state.returnUserId === MAIN);
        ok('nothing of it in localStorage but the credentials Jellyfin reads',
            env.sandbox.localStorage.getItem('jellyfin_profiles_managed') === null);
        const creds = JSON.parse(env.sandbox.localStorage.getItem('jellyfin_credentials'));
        ok('the page now signs in as the profile, on its menu page', creds.Servers[0].AccessToken === 'managed-token' && creds.Servers[0].UserId === KID
            && env.sandbox.window.location.hash === '#/mypreferencesmenu' && env.reloaded === 1);
        ok('and is not in the Restricted view', env.PP.isRestrictedView() === false && !!env.PP.managedSession());

        env.posts.length = 0;
        await env.PP.endManagedSettings();
        await env.settle();
        const end = env.posts.filter(p => p.url === 'plugins/homestead/manage/end');
        ok('Done ends it on the server with the managed token', end.length === 1 && /managed-token/.test(JSON.stringify(end[0].init.headers)));
        const back = JSON.parse(env.sandbox.localStorage.getItem('jellyfin_credentials'));
        ok('and returns to the session that opened it, at home', back.Servers[0].AccessToken === 'main-token' && back.Servers[0].UserId === MAIN && env.home === 1);
        ok('the managed session is forgotten', env.sandbox.sessionStorage.getItem('jellyfin_profiles_managed') === null && !env.PP.managedSession());
    }
    {
        const env = setup(MAIN, 'main-token');
        env.PP.masterPin = '0000';
        env.setRespond(url => url === 'plugins/homestead/manage/start' ? { status: 400, body: 'Invalid Master PIN code.' } : { status: 200, body: {} });
        let shown = '';
        env.PP.startManagedSettings({ profileUserId: KID, profileName: 'Sam' }, text => { shown = text; });
        await env.settle();
        ok('a refusal is said in the form (a wrong household PIN in the web\'s words, 1.1.3), and nothing changes', /Incorrect household PIN/.test(shown)
            && env.sandbox.sessionStorage.getItem('jellyfin_profiles_managed') === null
            && JSON.parse(env.sandbox.localStorage.getItem('jellyfin_credentials')).Servers[0].AccessToken === 'main-token', shown);
        const evil = setup(MAIN, 'main-token');
        evil.setRespond(() => ({ status: 400, body: '<img src=x onerror=alert(1)>' }));
        let said = '';
        evil.PP.startManagedSettings({ profileUserId: KID, profileName: '<b>Sam</b>' }, text => { said = text; });
        await evil.settle();
        ok('and the server\'s text and the name are escaped', !/<img|<b>/.test(said), said);
        const kids = setup(MAIN, 'main-token');
        kids.setRespond(() => ({ status: 400, body: 'No.' }));
        let kidsSaid = '';
        kids.PP.startManagedSettings({ profileUserId: KID, profileName: 'Kids' }, text => { kidsSaid = text; });
        await kids.settle();
        ok('a name ending in s takes the English possessive ("Kids\' settings")', /Kids' settings/.test(kidsSaid) && !/Kids's/.test(kidsSaid), kidsSaid);
    }

    console.log('\n── The first-use avatar step ─────────────────────────────────────');
    {
        const env = setup(KID, 'kid-token');
        let opened = null;
        env.PP.showOwnPictureDialog = (o) => { opened = o; return Promise.resolve(); };
        env.setRespond(url => url === 'plugins/homestead/me/first-avatar'
            ? { status: 200, body: { Ask: true, Reason: 'ask', Suggested: 'starter-owl' } }
            : { status: 200, body: {} });
        const account = env.PP._currentAccount();
        await env.PP.checkFirstAvatar(account);
        await env.settle();
        const asked = env.posts.filter(p => p.url === 'plugins/homestead/me/first-avatar');
        ok('a profile opened on the web asks the server, with its own token', asked.length === 1 && /kid-token/.test(JSON.stringify(asked[0].init.headers)));
        ok('the server says ask: the picker opens as the first-use step, its suggestion preselected',
            opened && opened.firstUse === true && opened.suggested === 'starter-owl', JSON.stringify(opened));
        opened = null;
        await env.PP.checkFirstAvatar(account);
        await env.settle();
        ok('once per account in a tab', env.posts.filter(p => p.url === 'plugins/homestead/me/first-avatar').length === 1 && opened === null);

        env.posts.length = 0;
        await env.PP._keepLetter();
        await env.settle();
        const keep = env.posts.filter(p => p.url === 'plugins/homestead/me/first-avatar');
        ok('Keep my letter (and Back) tells the server, which writes avatar = ""', keep.length === 1 && keep[0].body.KeepLetter === true, JSON.stringify(keep.map(k => k.body)));
    }
    {
        const env = setup(KID, 'kid-token');
        let opened = false;
        env.PP.showOwnPictureDialog = () => { opened = true; return Promise.resolve(); };
        env.setRespond(() => ({ status: 200, body: { Ask: false, Reason: 'chosen' } }));
        await env.PP.checkFirstAvatar(env.PP._currentAccount());
        await env.settle();
        ok('a synced choice (or an adopted avatar, or its own photo): not asked', !opened);
        const managed = setup(KID, 'managed-token');
        managed.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, profileName: 'Sam', token: 'managed-token', returnUserId: MAIN, returnToken: 'main-token' }));
        await managed.PP.checkFirstAvatar(managed.PP._currentAccount());
        await managed.settle();
        ok('never in "Change Kids\' settings"', managed.posts.filter(p => p.url === 'plugins/homestead/me/first-avatar').length === 0);
    }
    {
        const env = setup(MAIN, 'main-token');
        env.setRespond(() => ({ status: 200, body: { AvatarId: 'starter-panda' } }));
        const id = await env.PP.fetchAvatarSuggestion('main-token');
        ok('Add profile\'s suggestion comes from the server', id === 'starter-panda', id);
        env.setRespond(() => ({ status: 200, body: { AvatarId: 'starter-x"]<b>' } }));
        ok('  and nothing but a built-in avatar id is used', (await env.PP.fetchAvatarSuggestion('main-token')) === null);
        ok('Add profile preselects it', /fetchAvatarSuggestion\(masterState\.token\)\.then\(id => \{\s*if \(!this\.navIsCurrent\(ticket\) \|\| avatarPicker\.get\(\)\.image\) return;\s*this\._preselectAvatar\(content, id\);/.test(SRC));
    }

    console.log('\n── What a Restricted profile isn\'t shown (SyncPlay, Seerr) ──');
    {
        const fs = require('fs');
        const path = require('path');
        const CSS = fs.readFileSync(path.join(L.ROOT, 'Web', 'styles.css'), 'utf8');
        const body = SRC.slice(SRC.indexOf('syncRestrictedExtras: function'));
        const m = /document\.querySelectorAll\(\s*((?:'[^']*'\s*\+?\s*)+)\)/.exec(body);
        const list = m ? m[1].split(/'\s*\+\s*'/).join('').replace(/^'|'\s*$/g, '').split(',').map(x => x.trim()).filter(Boolean) : [];
        ok('Jellyfin\'s SyncPlay button, legacy and modern', list.includes('.headerSyncButton') && list.includes('button[aria-controls="app-sync-play-menu"]'), list.join(' | '));
        ok('Jellyfin Enhanced\'s Discover (tab, header link, drawer)', ['#je-native-tab-btn-recommendations', '#je-native-tab-link-recommendations', '.je-nav-recommendations-item'].every(x => list.includes(x)));
        ok('its Seerr results in search and on detail pages, request buttons included',
            ['#jellyseerr-search-icon', '.jellyseerr-section', '[data-jellyseerr-section]', '.jellyseerr-discovery-section', '.jellyseerr-request-button', '.jellyseerr-button-group'].every(x => list.includes(x)));
        const missing = list.filter(x => CSS.indexOf('html.jpf-household-restricted ' + x + ',') === -1);
        ok('styles.css hides every one for a Restricted profile, so nothing waits for the script', missing.length === 0, missing.join(' | '));
        ok('only for a Restricted profile: the script asks isRestrictedView, the CSS needs html.jpf-household-restricted',
            /syncRestrictedExtras: function \(\) \{\s*if \(!this\.isRestrictedView\(\)\) return;/.test(SRC));
    }

    console.log('\n── A profile with no type is Full (ruling 7 Dec) ─────────────────');
    {
        const env = D.loadPlugin(SRC);
        const s2 = env.sandbox;
        const UNTYPED = 'dddddddddddddddddddddddddddddddd';
        s2.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(LIST.concat([{ profileUserId: UNTYPED, profileName: 'Ted', isMaster: false }])));
        s2.ApiClient.getCurrentUserId = () => UNTYPED;
        const a = env.PP._currentAccount();
        ok('its role is Full, and it isn\'t in the Restricted view', a && a.role === 'full' && env.PP.isRestrictedView() === false, JSON.stringify(a));
        ok('/list\'s missing type reads as Full', env.PP.normalizeProfiles([{ ProfileUserId: UNTYPED }])[0].profileType === 'Full');
    }

    console.log('\n── Nothing of React\'s is replaced or removed (live crash, 7 Dec) ──');
    {
        // A fake MUI Avatar: React's own child (the fallback icon) must survive the paint.
        function fakeAvatar(withImg) {
            const child = { tagName: withImg ? 'IMG' : 'svg', attrs: { alt: 'stage' }, getAttribute(n) { return this.attrs[n]; }, setAttribute(n, v) { this.attrs[n] = v; } };
            const el = {
                children: [child], attrs: {}, props: {}, innerHTMLSet: false,
                querySelector(sel) { return sel === 'img' && withImg ? child : null; },
                getAttribute(n) { return Object.prototype.hasOwnProperty.call(this.attrs, n) ? this.attrs[n] : null; },
                hasAttribute(n) { return Object.prototype.hasOwnProperty.call(this.attrs, n); },
                setAttribute(n, v) { this.attrs[n] = String(v); },
                removeAttribute(n) { delete this.attrs[n]; },
                style: { props: {}, setProperty(k, v) { this.props[k] = v; }, removeProperty(k) { delete this.props[k]; } },
            };
            Object.defineProperty(el, 'innerHTML', { set() { el.innerHTMLSet = true; }, get() { return ''; } });
            return { el, child };
        }
        const env = setup(KID, 'kid-token');
        const account = env.PP._currentAccount();
        const a = fakeAvatar(false);
        env.PP._syncMuiUserButton({ querySelector: () => a.el }, account);
        ok('no Jellyfin picture: Homestead\'s is painted by attribute and CSS property only',
            !a.el.innerHTMLSet && a.el.children.length === 1 && /plugins\/homestead\/image\//.test(a.el.attrs['data-jpf-picture'] || '')
            && /^url\("/.test(a.el.style.props['--jpf-picture'] || ''), JSON.stringify(a.el.attrs));
        const b = fakeAvatar(true);
        b.el.attrs['data-jpf-picture'] = 'x'; b.el.style.props['--jpf-picture'] = 'url("x")';
        env.PP._syncMuiUserButton({ querySelector: () => b.el }, account);
        ok('Jellyfin\'s own picture: only its alt changes, and the paint comes off',
            !b.el.innerHTMLSet && b.child.attrs.alt === 'Sam' && !b.el.hasAttribute('data-jpf-picture') && !('--jpf-picture' in b.el.style.props));
        const c = fakeAvatar(false);
        env.PP._paintMuiAvatar(c.el, '/plugins/homestead/image/x?k=")bad');
        ok('an address that could break out of url("…") is never painted', !c.el.hasAttribute('data-jpf-picture'));

        // And statically: the functions that touch React's header and menus write no markup
        // into it and take nothing of it out.
        const body = name => { const i = SRC.indexOf('        ' + name + ': function'); const j = SRC.indexOf('\n        ', SRC.indexOf('\n        },', i)); return SRC.slice(i, j); };
        ['_syncMuiUserButton', '_paintMuiAvatar', 'syncHeaderUserButton', 'syncRestrictedExtras'].forEach(fn => {
            const b2 = body(fn);
            ok(fn + ': no innerHTML, replaceWith, replaceChildren, removeChild', b2.length > 0 && !/\.innerHTML\s*=|replaceWith|replaceChildren|removeChild/.test(b2));
        });
        const rem = body('_rememberOwnPicture');
        ok('_rememberOwnPicture paints MUI\'s avatar the same way', /this\._paintMuiAvatar\(mui, src\)/.test(rem) && !/mui\.innerHTML/.test(rem));
        ok('the old user menu row is gone (1.1.5)', SRC.indexOf('syncUserMenuEntry') === -1 && SRC.indexOf('profiles-user-menu-item') === -1);
        const CSS2 = require('fs').readFileSync(require('path').join(L.ROOT, 'Web', 'styles.css'), 'utf8');
        ok('styles.css draws the paint and hides React\'s children, without touching them',
            /\.MuiAvatar-root\[data-jpf-picture\] \{[^}]*background-image: var\(--jpf-picture\)/.test(CSS2) && /\.MuiAvatar-root\[data-jpf-picture\] > \* \{\s*visibility: hidden;/.test(CSS2));
    }

    console.log('\n── An administrator outside a household (1.1.1.1) ────────────────');
    {
        const ADMIN = 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee';
        const env = D.loadPlugin(SRC);
        const s2 = env.sandbox;
        s2.ApiClient.getCurrentUserId = () => ADMIN;
        s2.ApiClient.accessToken = () => 'admin-token';
        s2.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([{ profileUserId: ADMIN, profileName: 'Root', isMaster: true }]));
        let shown = 0;
        env.PP.showProfileOverlay = () => { shown++; };
        env.setRespond(url => url === 'plugins/homestead/list'
            ? { status: 200, body: [{ ProfileUserId: ADMIN, ProfileName: 'Root', IsMaster: true, IsAdministrator: true }] }
            : { status: 200, body: {} });
        env.PP.fetchAndRenderProfiles(s2.ApiClient, ADMIN, 'admin-token', true);
        await env.settle();
        ok('no Who\'s Watching for it', shown === 0);
        ok('it is no household account on the web: no cached list, no profile button takeover, no menu section',
            s2.localStorage.getItem('jellyfin_profiles_cached_list') === null && env.PP._currentAccount() === null && env.PP._isAdminOutsideHousehold() === true);
        const before = env.posts.length;
        env.PP.interceptHomeAndShowProfiles();
        await env.settle();
        ok('and the home page stops asking for the list', env.posts.length === before && shown === 0);
        let opened = 0;
        const realOverlay = env.PP.showProfileOverlay;
        env.PP.handleBubbleClick();
        ok('Switch profile opens nothing', shown === 0);
        ok('Add profile is never offered to it', /const canAdd = [^;]*!this\._isAdminOutsideHousehold\(\);/.test(SRC));
        ok('the server\'s preferences say so too', /AdministratorOutsideHousehold\) === true\) \{\s*this\._markAdminOutsideHousehold\(master\);/.test(SRC));

        // The label: the same words as the server's refusal, where Add profile and Manage
        // Profiles would be.
        const cs = require('fs').readFileSync(require('path').join(L.ROOT, 'Controllers', 'ProfilesBaseController.cs'), 'utf8');
        const serverWords = (/AdminNotHouseholdMessage =\s*"([^"]+)"/.exec(cs) || [])[1];
        const webWords = (/'admin\.noProfiles': "([^"]+)"/.exec(SRC) || [])[1];
        ok('the web says what the server says: "' + webWords + '"', !!serverWords && serverWords === webWords, serverWords + ' / ' + webWords);
        ok('on Jellyfin\'s menu page, for an administrator outside a household', /if \(onMenu && this\._homesteadTicks > 0 && this\._isAdminOutsideHousehold\(\)\) this\.syncAdminNote\(\);/.test(SRC)
            && /syncAdminNote: function[\s\S]{0,900}heading\.textContent = t\('admin\.profilesTitle'\);[\s\S]{0,200}line\.textContent = t\('admin\.noProfiles'\);[\s\S]{0,300}insertBefore\(note, title\.nextSibling\)/.test(SRC));
        ok('in Manage Profiles, for an administrator that already has profiles', /this\.isManageMode && masterProfile && masterProfile\.isAdministrator\s*\? `<p class="jpf-admin-note" id="profiles-admin-note">\$\{t\('admin\.noProfiles'\)\}<\/p>`/.test(SRC));
        const dash = require('fs').readFileSync(require('path').join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');
        ok('and on the settings page, by the households list', /id="adminNoProfilesNote"[\s\S]{0,120}Administrator accounts can't have profiles\./.test(dash));
        ok('the first-use picker waits for Jellyfin to have drawn the page', /&& this\._viewShowFired && !document\.getElementById\('profiles-gate-overlay'\)\)/.test(SRC));

        const house = D.loadPlugin(SRC);
        house.sandbox.ApiClient.getCurrentUserId = () => ADMIN;
        house.sandbox.ApiClient.accessToken = () => 'admin-token';
        let shown2 = 0;
        house.PP.showProfileOverlay = () => { shown2++; };
        house.setRespond(url => url === 'plugins/homestead/list'
            ? { status: 200, body: [{ ProfileUserId: ADMIN, ProfileName: 'Root', IsMaster: true, IsAdministrator: true }, { ProfileUserId: KID, ProfileName: 'Sam', IsMaster: false, ProfileType: 'Restricted' }] }
            : { status: 200, body: {} });
        house.PP.fetchAndRenderProfiles(house.sandbox.ApiClient, ADMIN, 'admin-token', true);
        await house.settle();
        ok('an administrator that already is a household main keeps its Who\'s Watching', shown2 === 1 && !house.PP._isAdminOutsideHousehold());
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
