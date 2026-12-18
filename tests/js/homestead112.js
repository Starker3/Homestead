// Homestead 1.1.2 on the web: Forgot the household PIN? and the Extra menu items a
// Restricted profile may see. The server's side is in tests/cs/restricted (5).
//
//   node tests/js/homestead112.js

'use strict';
const fs = require('fs');
const path = require('path');
const L = require('./_lib');
const D = require('./_stubdom');

const SRC = L.readProfiles();
const CSS = fs.readFileSync(path.join(L.ROOT, 'Web', 'styles.css'), 'utf8');

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}

const MAIN = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
const KID = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
function fakeEl(opts) {
    const classes = new Set(opts.classes || []);
    return {
        id: opts.id || '', className: Array.from(classes).join(' '),
        classList: {
            add: c => classes.add(c), remove: c => classes.delete(c), contains: c => classes.has(c),
            toggle: (c, on) => { if (on) classes.add(c); else classes.delete(c); return on; },
            [Symbol.iterator]: () => classes.values(),
            get length() { return classes.size; }
        },
        _classes: classes,
        getAttribute: n => (n === 'href' ? opts.href || null : null),
        closest: sel => (sel === '.jellyfinEnhancedSection' ? opts.section || null : null)
    };
}

(async () => {
    console.log('\n── Extra menu items: keys ─────────────────────────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const key = (o, w) => PP._menuItemKey(Object.assign(fakeEl(o), { classList: Array.from(o.classes || []) }), w);
        ok('an item with an id is keyed by it', key({ id: 'jellyfinEnhancedUserPrefsLink', classes: ['listItem-border'] }, 'menu') === 'menu:#jellyfinEnhancedUserPrefsLink');
        ok('else by its own class, not Jellyfin\'s shared ones', key({ classes: ['navMenuOption', 'lnkMediaFolder', 'emby-button', 'je-nav-bookmarks-item'] }, 'drawer') === 'drawer:.je-nav-bookmarks-item');
        ok('else by its address', key({ classes: ['navMenuOption'], href: '#/calendar' }, 'drawer') === 'drawer:#/calendar');
        ok('Seerr\'s own entries are never offered', PP._isSeerrItem('drawer:.je-nav-recommendations-item') && !PP._isSeerrItem('drawer:.je-nav-bookmarks-item'));
    }

    console.log('\n── Extra menu items: learnt, offered, saved ──────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        PP._pluginMenuElements = () => [
            { el: fakeEl({}), key: 'drawer:.je-nav-bookmarks-item', name: 'Bookmarks', plugin: 'Jellyfin Enhanced', where: 'drawer' },
            { el: fakeEl({}), key: 'menu:#jellyfinEnhancedUserPrefsLink', name: 'Jellyfin Enhanced - User Settings', plugin: 'Jellyfin Enhanced', where: 'menu' },
            { el: fakeEl({}), key: 'drawer:.je-nav-recommendations-item', name: 'Discover', plugin: 'Jellyfin Enhanced', where: 'drawer' }
        ];
        PP.discoverPluginMenuItems();
        const known = PP.readPluginMenuItems();
        ok('the main account\'s browser remembers what plugins add, with names', known['drawer:.je-nav-bookmarks-item'] && known['drawer:.je-nav-bookmarks-item'].name === 'Bookmarks'
            && known['menu:#jellyfinEnhancedUserPrefsLink']);
        ok('  never Seerr\'s', !known['drawer:.je-nav-recommendations-item']);
        const html = PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: ['drawer:.je-nav-bookmarks-item'] });
        ok('Edit Profile lists them, the allowed one on, the rest off (the default)',
            /data-key="drawer:\.je-nav-bookmarks-item" checked/.test(html) && /data-key="menu:#jellyfinEnhancedUserPrefsLink"\s*\/>/.test(html), html.slice(0, 400));
        ok('  with its plugin and where it is', /Jellyfin Enhanced · Side menu/.test(html) && /Jellyfin Enhanced · Menu page/.test(html));
        ok('  and says showing doesn\'t allow changing', /Showing an item doesn't let Sam change anything/.test(html));
        const none = D.loadPlugin(SRC).PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: [] });
        ok('none learnt yet: it says how to find them', /Open Jellyfin's menu page and side menu once in this browser/.test(none));

        const inputs = [{ checked: true, getAttribute: () => 'drawer:.je-nav-bookmarks-item' }, { checked: false, getAttribute: () => 'menu:#x' }];
        const box = { querySelectorAll: () => inputs };
        ok('the form sends the ticked keys', JSON.stringify(PP.readAllowedMenuItems({ querySelector: s => (s === '#edit-menu-items' ? box : null) })) === '["drawer:.je-nav-bookmarks-item"]');
        ok('  and nothing (unchanged) when the section isn\'t there', PP.readAllowedMenuItems({ querySelector: () => null }) === undefined);
        ok('  in the /update body', /allowedMenuItems: this\.readAllowedMenuItems\(content\)/.test(SRC));
        ok('the section is only for a Restricted profile, opened by the main account or a Full profile',
            /isSub && profile\.profileType === 'Restricted' && this\.canActAsMain\(\) \? this\.renderSection\('menu',\s*t\('menuItems\.title'\)/.test(SRC));

        env.setRespond(url => url === 'plugins/homestead/household/plugins' ? { status: 200, body: [{ Name: 'Jellyfin Enhanced', ChangesAllowed: false }] } : { status: 200, body: {} });
        const note = { getAttribute: () => 'Jellyfin Enhanced', textContent: '', style: {} };
        await PP.fillMenuItemNotes({ querySelectorAll: () => [note] }, 'main-token');
        ok('an item whose plugin may not make changes says so', /Allow Restricted profiles to make changes.* for Jellyfin Enhanced/.test(note.textContent) && note.style.display === 'block', note.textContent);
    }

    console.log('\n── Extra menu items: what the Restricted profile sees ────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const section = fakeEl({ classes: ['jellyfinEnhancedSection'] });
        const bookmarks = fakeEl({ classes: ['navMenuOption', 'jpf-restricted-hidden'], section });
        const panel = fakeEl({ classes: ['navMenuOption'], section });
        const seerr = fakeEl({ classes: ['navMenuOption'], section });
        PP._pluginMenuElements = () => [
            { el: bookmarks, key: 'drawer:.je-nav-bookmarks-item' },
            { el: panel, key: 'drawer:#jellyfinEnhancedSettingsLink' },
            { el: seerr, key: 'drawer:.je-nav-recommendations-item' }
        ];
        PP.markAllowedPluginItems({ allowedMenuItems: ['drawer:.je-nav-bookmarks-item', 'drawer:.je-nav-recommendations-item'] });
        ok('an allowed item is kept, and its section shown', bookmarks._classes.has('jpf-keep') && !bookmarks._classes.has('jpf-restricted-hidden') && section._classes.has('jpf-has-allowed'));
        ok('  the others stay hidden', !panel._classes.has('jpf-keep'));
        ok('  Seerr\'s even if allowed', !seerr._classes.has('jpf-keep'));
        ok('styles.css hides every plugin side-menu item not kept, and Jellyfin Enhanced\'s section unless one is',
            /html\.jpf-household-restricted \.MuiDrawer-root \.navMenuOption:not\(\.jpf-keep\),/.test(CSS) && /html\.jpf-household-restricted \.jellyfinEnhancedSection:not\(\.jpf-has-allowed\),/.test(CSS));
        ok('the menu page keeps a kept row (its allowlist rule skips .jpf-keep)', /\.listItem-border:not\(\.lnkSubtitlePreferences\):not\(\.lnkPlaybackPreferences\):not\(\.jpf-keep\)/.test(CSS));
        ok('kept before the menu page\'s hiding pass runs', /if \(this\._restrictedSeen\) this\.markAllowedPluginItems\(account\);[\s\S]{0,400}if \(onMenu\) this\.syncMenuSection\(account\);/.test(SRC));
        ok('/list\'s allowedMenuItems reaches the account', /allowedMenuItems: pick\(p, 'allowedMenuItems', \[\]\)/.test(SRC) && /allowedMenuItems: Array\.isArray\(me\.allowedMenuItems\)/.test(SRC));
    }

    console.log('\n── Forgot the household PIN? ─────────────────────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const html = PP._pinPadHtml({ profile: {}, title: 'x', inputId: 'i', errorId: 'e', cancelId: 'c', cancelLabel: 'C', submitId: 's', submitLabel: 'S', forgot: true });
        // 1.1.20: the apps' wording, "Forgot the PIN?" (tests/js/pinreset1120.js).
        ok('the household PIN pad offers "Forgot the PIN?"', /class="jpf-pin-forgot focusable">Forgot the PIN\?</.test(html));
        ok('  not a profile\'s own PIN pad', !/jpf-pin-forgot/.test(PP._pinPadHtml({ profile: {}, title: 'x', inputId: 'i', errorId: 'e', cancelId: 'c', cancelLabel: 'C', submitId: 's', submitLabel: 'S' })));
        ok('  on every household PIN prompt (Manage Profiles, Add profile, Quick Connect)',
            (SRC.match(/forgot: true/g) || []).length >= 2 && /submitLabel: t\('common\.submit'\),\s*forgot: true\s*\}\);\s*this\._bindPinForgot\(content\);/.test(SRC));
        let alerted = '';
        PP.showAlert = (title, text) => { alerted = text; };
        env.setRespond(() => ({ status: 404, body: '' }));
        await PP.showHouseholdPinReset();
        await env.settle();
        ok('an older server, or a caller that may not: "Ask your server\'s administrator"', /Ask your server's administrator to reset the household PIN\./.test(alerted), alerted);
        ok('it sends the main account\'s password and the new PIN, checked as 4 digits twice',
            /body: JSON\.stringify\(\{ Password: password, NewPin: pin \}\)/.test(SRC) && /if \(!\/\^\[0-9\]\{4\}\$\/\.test\(pin\)\) \{ show\(t\('pinReset\.pinFormat'\)\); return; \}/.test(SRC)
            && /if \(pin !== again\) \{ show\(t\('pinReset\.pinsDiffer'\)\); return; \}/.test(SRC));
        ok('the password field is a password field', /type="password" id="jpf-pin-reset-password"/.test(SRC));
    }

    console.log('\n── Browser state from another build ─────────────────────────');
    {
        const env = D.loadPlugin(SRC);
        const ls = env.sandbox.localStorage, ss = env.sandbox.sessionStorage;
        ls.setItem('jpf-storage-version', '1.1.0');
        ['jellyfin_profiles_cached_list', 'jellyfin_profiles_look', 'jellyfin_profiles_library_art'].forEach(k => ls.setItem(k, 'old'));
        ls.setItem('jellyfin_profiles_main_token', 'kept'); ls.setItem('jellyfin_profiles_master_state', 'kept');
        ss.setItem('jpf-first-avatar', 'x'); ss.setItem('jellyfin_profiles_managed', 'kept');
        ok('another build\'s caches are dropped on start', env.PP.migrateStorage() === true
            && ['jellyfin_profiles_cached_list', 'jellyfin_profiles_look', 'jellyfin_profiles_library_art'].every(k => ls.getItem(k) === null)
            && ss.getItem('jpf-first-avatar') === null);
        ok('  sign-in state is kept: the main session, the household, a managed session', ls.getItem('jellyfin_profiles_main_token') === 'kept' && ls.getItem('jellyfin_profiles_master_state') === 'kept' && ss.getItem('jellyfin_profiles_managed') === 'kept');
        ls.setItem('jellyfin_profiles_cached_list', 'new');
        ok('  once: the same build keeps its own', env.PP.migrateStorage() === false && ls.getItem('jellyfin_profiles_cached_list') === 'new');
        ok('  run first thing in init', /init: function \(\) \{\s*this\.migrateStorage\(\);/.test(SRC));
    }

    console.log('\n── An administrator: no Switch profile from a list left in the browser (1.1.2.1) ──');
    {
        const ADMIN = 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee';
        const stale = JSON.stringify([
            { profileUserId: ADMIN, profileName: 'Root', isMaster: true, isAdministrator: true, profileType: 'Full' },
            { profileUserId: KID, profileName: 'old kid', isMaster: false, profileType: 'Restricted' }]);
        const env = D.loadPlugin(SRC);
        env.sandbox.ApiClient.getCurrentUserId = () => ADMIN;
        env.sandbox.ApiClient.accessToken = () => 'admin-token';
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', stale);
        ok('an administrator main account isn\'t drawn as one before the server says it is', env.PP._currentAccount() === null);
        env.setRespond(url => url === 'plugins/homestead/preferences'
            ? { status: 200, body: { AskOnStartup: false, SwitcherLocation: 'menu', MasterUserId: ADMIN, AdministratorOutsideHousehold: true } } : { status: 200, body: {} });
        env.PP.loadSwitcherPrefs();
        await env.settle();
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', stale);
        ok('outside a household: never, even with a household list left in the browser', env.PP._isAdminOutsideHousehold() && env.PP._currentAccount() === null);
        ok('  so no menu-page section, no Switch profile, no profile-button takeover (all need the account)',
            /syncMenuSection: function \(account\) \{\s*if \(!account\) return;/.test(SRC) && /if \(!btn \|\| !this\._currentAccount\(\) \|\| !this\.isRestrictedView\(\)\) return;/.test(SRC));
        ok('  and what a list from before drew is taken away when the server says so',
            /querySelectorAll\('#jpf-menu-head, \.jpf-menu-switch, \.jpf-menu-pin'\), el => el\.remove\(\)\)/.test(SRC));

        const house = D.loadPlugin(SRC);
        house.sandbox.ApiClient.getCurrentUserId = () => ADMIN;
        house.sandbox.ApiClient.accessToken = () => 'admin-token';
        house.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', stale);
        house.setRespond(url => url === 'plugins/homestead/preferences'
            ? { status: 200, body: { AskOnStartup: true, SwitcherLocation: 'menu', MasterUserId: ADMIN, AdministratorOutsideHousehold: false } } : { status: 200, body: {} });
        house.PP.loadSwitcherPrefs();
        await house.settle();
        const acct = house.PP._currentAccount();
        ok('an administrator that is a household main: drawn once the server says so', acct && acct.role === 'main', JSON.stringify(acct));
        // 1.1.2.1 (live): Jellyfin's dropdown (Dashboard, Quick Connect, Sign out) for everyone
        // but a Restricted profile; the user button is taken over only for that.
        const click = (env) => {
            let prevented = false;
            const listeners = [];
            const doc = env.sandbox.document;
            const orig = doc.addEventListener;
            doc.addEventListener = (type, fn, cap) => { if (type === 'click') listeners.push(fn); return orig && orig.call(doc, type, fn, cap); };
            env.PP._profileButtonBound = false;
            env.PP._bindProfileButton();
            const btn = { closest: () => btn };
            env.sandbox.window.location.hash = '#/home';
            listeners.forEach(fn => fn({ target: btn, preventDefault() { prevented = true; }, stopPropagation() {}, stopImmediatePropagation() {} }));
            return { prevented, hash: env.sandbox.window.location.hash };
        };
        const who = (id, list) => { const e = D.loadPlugin(SRC); e.sandbox.ApiClient.getCurrentUserId = () => id; e.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(list)); return e; };
        const LIST2 = [{ profileUserId: MAIN, profileName: 'Alex', isMaster: true }, { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted' }, { profileUserId: 'cccccccccccccccccccccccccccccccc', profileName: 'Maya', isMaster: false, profileType: 'Full' }];
        const kidClick = click(who(KID, LIST2));
        ok('a Restricted profile\'s user button opens the menu page', kidClick.prevented && kidClick.hash === '#/mypreferencesmenu', JSON.stringify(kidClick));
        const mainClick = click(who(MAIN, LIST2));
        ok('the main account keeps Jellyfin\'s dropdown (Sign out, Quick Connect, Dashboard)', !mainClick.prevented && mainClick.hash === '#/home', JSON.stringify(mainClick));
        const fullClick = click(who('cccccccccccccccccccccccccccccccc', LIST2));
        ok('  a Full profile too', !fullClick.prevented);
        const loner = click(who('dddddddddddddddddddddddddddddddd', LIST2));
        ok('  an account this browser holds no list for (yet) too', !loner.prevented);
        // Any account that isn't an administrator may start a household, as in the apps: with no
        // profiles yet it is the main account of a household of one (/list answers it so).
        const ONE = 'abababababababababababababababab';
        const single = click(who(ONE, [{ profileUserId: ONE, profileName: 'Kim', isMaster: true }]));
        ok('  an ordinary account with no profiles yet (a household of one) too: Quick Connect and Sign Out stay', !single.prevented);
        const adminOut = who(ADMIN, JSON.parse(stale)); adminOut.PP._adminOutsideFor = ADMIN;
        ok('  an administrator outside a household too, with a list left in the browser', !click(adminOut).prevented);
        const adminMain = who(ADMIN, JSON.parse(stale)); adminMain.PP._adminCheckedFor = ADMIN;
        ok('  an administrator household main too', !click(adminMain).prevented);

        const plain = D.loadPlugin(SRC);
        plain.sandbox.ApiClient.getCurrentUserId = () => MAIN;
        plain.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([{ profileUserId: MAIN, profileName: 'Alex', isMaster: true }]));
        ok('an ordinary main account isn\'t held back', plain.PP._currentAccount() && plain.PP._currentAccount().role === 'main');
    }

    console.log('\n── The user dropdown (1.1.2.1) ────────────────────────────────────');
    {
        // 1. Nothing in the dropdown is hidden for anyone but a Restricted profile: every rule
        //    that can reach it needs html.jpf-household-restricted, and the plugin-row rules
        //    are scoped to the menu page and the side menu.
        const rules = CSS.split('}').map(r => r.split('{')[0]).filter(sel => /display:\s*none/.test(CSS.slice(CSS.indexOf(sel), CSS.indexOf(sel) + sel.length + 200)));
        const reach = sel => sel.split(',').map(x => x.trim()).filter(x => /app-user-menu|MuiMenuItem|MuiPopover|MuiMenu-|MuiList\b|\[role="menuitem"\]/.test(x));
        const loose = rules.flatMap(reach).filter(x => x.indexOf('html.jpf-household-restricted ') !== 0);
        ok('no hiding rule reaches the dropdown outside a Restricted session', loose.length === 0, loose.join(' | '));
        const drawerOnly = CSS.match(/html\.jpf-household-restricted \.MuiDrawer-root \.navMenuOption:not\(\.jpf-keep\)/);
        ok('  the side-menu plugin rule is the side menu\'s only (.MuiDrawer-root), never the dropdown', !!drawerOnly && !/\.navMenuOption(?!:not)[^{]*app-user-menu/.test(CSS));
        ok('  and the Restricted cut takes Settings and allowed items only', /html\.jpf-household-restricted #app-user-menu \.MuiMenuItem-root:not\(\[href\^="#\/mypreferencesmenu"\]\):not\(\.jpf-keep\),/.test(CSS));
        ok('  no script hides a dropdown item: it only marks kept ones', !/app-user-menu[^\n]*jpf-restricted-hidden/.test(SRC));

        // 3. A Restricted profile allowed a dropdown-only item gets the dropdown (cut down).
        const ADMIN2 = 'ffffffffffffffffffffffffffffffff';
        const listWith = keys => JSON.stringify([{ profileUserId: MAIN, profileName: 'Alex', isMaster: true }, { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted', allowedMenuItems: keys }]);
        const kidEnv = keys => { const e = D.loadPlugin(SRC); e.sandbox.ApiClient.getCurrentUserId = () => KID; e.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', listWith(keys)); return e; };
        const press = (env) => {
            let prevented = false; const listeners = []; const doc = env.sandbox.document; const orig = doc.addEventListener;
            doc.addEventListener = (type, fn, cap) => { if (type === 'click') listeners.push(fn); return orig && orig.call(doc, type, fn, cap); };
            env.PP._profileButtonBound = false; env.PP._bindProfileButton();
            const btn = { closest: () => btn };
            listeners.forEach(fn => fn({ target: btn, preventDefault() { prevented = true; }, stopPropagation() {}, stopImmediatePropagation() {} }));
            return prevented;
        };
        ok('a Restricted profile with no dropdown item allowed: its button opens the menu page', press(kidEnv(['drawer:.je-nav-bookmarks-item'])) === true);
        ok('  with one allowed (dropdown:#jellyfinEnhancedUserMenuLink): the dropdown opens, cut down', press(kidEnv(['dropdown:#jellyfinEnhancedUserMenuLink'])) === false);
        const env = kidEnv(['dropdown:#jellyfinEnhancedUserMenuLink']);
        const el = fakeEl({ id: 'jellyfinEnhancedUserMenuLink', classes: ['MuiMenuItem-root'] });
        env.PP._pluginMenuElements = () => [{ el, key: 'dropdown:#jellyfinEnhancedUserMenuLink' }];
        env.PP.markAllowedPluginItems(env.PP._currentAccount());
        ok('  and the allowed item is kept (jpf-keep), so styles.css shows it', el._classes.has('jpf-keep'));
        ok('Jellyfin\'s own dropdown items are never offered as extra items (Profile, Settings, Dashboard, Metadata Manager, Quick Connect)',
            ['#/userprofile?userId=x', '#/mypreferencesmenu', '#/dashboard', '#/metadata', '#/quickconnect'].every(h => env.PP.JELLYFIN_DROPDOWN_HREF.test(h)) && !env.PP.JELLYFIN_DROPDOWN_HREF.test('#'));
        const named = kidEnv([]);
        named.sandbox.localStorage.setItem(named.PP.PLUGIN_ITEMS_KEY, JSON.stringify({ 'dropdown:#jellyfinEnhancedUserMenuLink': { name: 'Jellyfin Enhanced', plugin: 'Jellyfin Enhanced', where: 'dropdown', seen: Date.now() } }));
        const html = named.PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: ['dropdown:#jellyfinEnhancedUserMenuLink'] });
        ok('Edit Profile names where it is: User menu', /User menu/.test(html));
    }

    console.log('\n── Switch profile in the user dropdown (1.1.2.2) ─────────────────');
    {
        const ADMIN3 = 'abababababababababababababababab';
        const FULL3 = 'cccccccccccccccccccccccccccccccc';
        const list3 = (extra) => JSON.stringify([
            { profileUserId: MAIN, profileName: 'Alex', isMaster: true },
            { profileUserId: FULL3, profileName: 'Maya', isMaster: false, profileType: 'Full' },
            { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted', allowedMenuItems: extra || [] },
            { profileUserId: ADMIN3, profileName: 'Root', isMaster: true, isAdministrator: true }]);
        const as = (id, extra, setup) => { const e = D.loadPlugin(SRC); e.sandbox.ApiClient.getCurrentUserId = () => id; e.sandbox.ApiClient.accessToken = () => 'tok'; e.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', list3(extra)); if (setup) setup(e); return e.PP._dropdownSwitchWanted(); };
        ok('the main account gets it', as(MAIN) === true);
        ok('a Full profile gets it', as(FULL3) === true);
        ok('a Restricted profile with no dropdown item allowed: no (its button opens the menu page)', as(KID) === false);
        ok('a Restricted profile that gets the dropdown: yes', as(KID, ['dropdown:#jellyfinEnhancedUserMenuLink']) === true);
        ok('an administrator main account: only once /preferences confirms it', as(ADMIN3) === false && as(ADMIN3, null, e => { e.PP._adminCheckedFor = ADMIN3; }) === true);
        ok('an administrator outside a household: never', as(ADMIN3, null, e => { e.PP._adminCheckedFor = ADMIN3; e.PP._adminOutsideFor = ADMIN3; }) === false);
        ok('an account this browser holds no list for: not until its list arrives', as('99999999999999999999999999999999') === false);
        {
            // An ordinary account with no profiles yet: the main account of a household of one,
            // so Switch profile leads to Who's Watching with Add profile (live check, 8 Dec).
            const ONE = 'abababababababababababababababab';
            const e = D.loadPlugin(SRC);
            e.sandbox.ApiClient.getCurrentUserId = () => ONE;
            e.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([{ profileUserId: ONE, profileName: 'Kim', isMaster: true }]));
            ok('an ordinary account with no profiles yet (a household of one) gets it', e.PP._dropdownSwitchWanted() === true);
            ok('  and is not a Restricted view, so nothing in its dropdown is hidden', e.PP.isRestrictedView() === false);
        }
        ok('a managed session ("Change Kids\' settings"): never', as(KID, ['dropdown:#jellyfinEnhancedUserMenuLink'], e => {
            e.sandbox.ApiClient.accessToken = () => 'managed-token';
            e.sandbox.sessionStorage.setItem('jellyfin_profiles_managed', JSON.stringify({ profileId: KID, token: 'managed-token' }));
        }) === false);

        // Nothing of React's is touched: a fake MUI list keeps its own children, ours goes first.
        const env = D.loadPlugin(SRC);
        env.sandbox.ApiClient.getCurrentUserId = () => MAIN;
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', list3());
        const mk = (tag, cls) => {
            const el = { tagName: tag, className: cls, attrs: {}, children: [], parentNode: null, listeners: {}, style: {}, textContent: '',
                setAttribute(n, v) { this.attrs[n] = v; }, getAttribute(n) { return this.attrs[n] || null; },
                appendChild(c) { c.parentNode = this; this.children.push(c); return c; },
                addEventListener(t, f) { this.listeners[t] = f; },
                querySelector(sel) { const want = sel.replace(/:not\([^)]*\)/, '').replace('.', ''); const walk = (n) => { for (const c of n.children) { if (String(c.className).split(' ').includes(want) && c.id !== 'jpf-dropdown-switch') return c; const f = walk(c); if (f) return f; } return null; }; return walk(this); },
                remove() { const p = this.parentNode; if (p) p.children.splice(p.children.indexOf(this), 1); this.parentNode = null; } };
            Object.defineProperty(el, 'firstChild', { get() { return this.children[0] || null; } });
            Object.defineProperty(el, 'firstElementChild', { get() { return this.children[0] || null; } });
            return el;
        };
        const listEl = mk('UL', 'MuiList-root MuiMenu-list');
        listEl.insertBefore = (node, ref) => { if (node.parentNode) node.remove(); node.parentNode = listEl; const i = ref ? listEl.children.indexOf(ref) : listEl.children.length; listEl.children.splice(i < 0 ? listEl.children.length : i, 0, node); return node; };
        const profile = mk('A', 'MuiButtonBase-root MuiMenuItem-root css-abc Mui-focusVisible');
        const pIcon = mk('DIV', 'MuiListItemIcon-root css-i'); profile.appendChild(pIcon);
        const pText = mk('DIV', 'MuiListItemText-root css-t'); profile.appendChild(pText); pText.appendChild(mk('SPAN', 'MuiTypography-root css-y'));
        const settings = mk('A', 'MuiButtonBase-root MuiMenuItem-root css-abc');
        listEl.appendChild(profile); listEl.appendChild(settings);
        const before = { profileClass: profile.className, kids: listEl.children.slice(), iconClass: pIcon.className };
        let ours = null;
        env.sandbox.document.querySelector = sel => (/app-user-menu/.test(sel) ? listEl : null);
        env.sandbox.document.getElementById = id => (id === 'jpf-dropdown-switch' ? ours : null);
        env.sandbox.document.createElement = tag => { const e = mk(tag.toUpperCase(), ''); if (tag === 'li') ours = e; return e; };
        env.PP.syncDropdownSwitch();
        ok('Switch profile goes first in the list', listEl.children[0] === ours && ours && ours.id === 'jpf-dropdown-switch' && ours.attrs.role === 'menuitem' && ours.attrs.tabindex === '-1');
        ok('  React\'s own items are all still there, in their order, and unchanged', listEl.children[1] === profile && listEl.children[2] === settings && listEl.children.length === 3
            && profile.className === before.profileClass && pIcon.className === before.iconClass);
        ok('  it borrows the MUI item\'s look (its classes, without the focus state)', /MuiMenuItem-root css-abc/.test(ours.className) && !/Mui-focusVisible/.test(ours.className) && /jpf-keep/.test(ours.className));
        env.PP.syncDropdownSwitch();
        ok('  once: a second pass changes nothing', listEl.children.length === 3 && listEl.children[0] === ours);
        listEl.children.splice(0, 1); listEl.children.push(ours);
        env.PP.syncDropdownSwitch();
        ok('  put back on top when React redraws the list around it', listEl.children[0] === ours && listEl.children.length === 3);
        let closed = 0; env.PP.closeUserMenu = () => { closed++; };
        ours.listeners.click({ preventDefault() {}, stopPropagation() {} });
        ok('  a click closes the menu (Who\'s Watching follows)', closed === 1);
        const body = (n) => { const i = SRC.indexOf('        ' + n + ': function'); return SRC.slice(i, SRC.indexOf('\n        },', i)); };
        ok('  the code writes nothing to an element it didn\'t make (reads sample, inserts its own)', !/sample\.(className|setAttribute|appendChild|remove|innerHTML)\s*=?/.test(body('syncDropdownSwitch').replace(/sample\.className \|\| ''/g, '')) && !/innerHTML/.test(body('syncDropdownSwitch')));
        ok('it is put in when the dropdown opens, and watched there', /this\._userMenuInner = new MutationObserver\(\(\) => this\.syncDropdownSwitch\(\)\);/.test(SRC));
    }

    console.log('\n── Another account in the same page (1.1.2.2, live 8 Dec) ────────');
    {
        const ADMIN4 = 'edededededededededededededededed';
        const env = D.loadPlugin(SRC);
        let who = ADMIN4;
        env.sandbox.ApiClient.getCurrentUserId = () => who;
        env.PP._noteSignedInUser();
        // The administrator's answer: no Who's Watching, outside a household.
        env.PP._cacheSwitcherPrefs(false, 'button', ADMIN4);
        env.PP._adminOutsideFor = ADMIN4;
        env.PP._panicLinkAvailable = false;
        ok('the administrator: no Who\'s Watching', env.PP.shouldAskOnStartup() === false);
        // Signed out, the household main signs in, same page.
        who = MAIN;
        env.PP._noteSignedInUser();
        ok('the next account forgets the administrator\'s preferences in memory', env.PP._switcherPrefs === null && env.PP._panicLinkAvailable === null);
        ok('  and its administrator decisions', env.PP._adminOutsideFor === null && env.PP._adminCheckedFor === null);
        ok('  the administrator\'s cached preferences don\'t apply to it', env.PP.getSwitcherPrefs() === null);
        env.PP._cacheSwitcherPrefs(true, 'menu', MAIN);
        ok('  its own answer (Who\'s Watching on) is what counts', env.PP.shouldAskOnStartup() === true);
        ok('  looked at on every route check, before anything decides', /checkRoute: function \(\) \{[\s\S]{0,700}this\._noteSignedInUser\(\);/.test(SRC));
        // The owner's sequence: the administrator, Sign Out (nobody signed in), then the main.
        const seq = D.loadPlugin(SRC);
        let cur = ADMIN4;
        seq.sandbox.ApiClient.getCurrentUserId = () => cur;
        seq.PP._noteSignedInUser();
        seq.PP._cacheSwitcherPrefs(false, 'button', ADMIN4);
        seq.PP._markAdminOutsideHousehold(ADMIN4);
        cur = '';
        seq.PP._noteSignedInUser();
        ok('Sign Out (nobody signed in): the administrator\'s state is gone', seq.PP._switcherPrefs === null && seq.PP._adminOutsideFor === null);
        cur = MAIN;
        seq.PP._noteSignedInUser();
        seq.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([{ profileUserId: MAIN, profileName: 'Alex', isMaster: true }, { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted' }]));
        const acct = seq.PP._currentAccount();
        ok('  then the main account is a household account again (its menu-page section, Switch profile)', acct && acct.role === 'main' && !seq.PP._isAdminOutsideHousehold(), JSON.stringify(acct));
        ok('  and gets Switch profile in the dropdown', seq.PP._dropdownSwitchWanted() === true);
        seq.PP._cacheSwitcherPrefs(true, 'menu', MAIN);
        ok('  and Who\'s Watching once its own preferences say so', seq.PP.shouldAskOnStartup() === true);

        const same = D.loadPlugin(SRC);
        same.sandbox.ApiClient.getCurrentUserId = () => MAIN;
        same.PP._noteSignedInUser();
        same.PP._cacheSwitcherPrefs(true, 'menu', MAIN);
        same.PP._noteSignedInUser();
        ok('the same account keeps what it learnt', same.PP._switcherPrefs && same.PP._switcherPrefs.askOnStartup === true);
    }

    console.log('\n── A page load that isn\'t home (1.1.2.3, live 8 Dec) ─────────────');
    {
        const ADMIN4 = 'edededededededededededededededed';
        // A reload on the menu page: init asked before the client had its token, so nothing
        // was known; the route check asks on this page too, once.
        const env = D.loadPlugin(SRC);
        env.sandbox.ApiClient.getCurrentUserId = () => ADMIN4;
        env.sandbox.window.location.hash = '#/mypreferencesmenu';
        env.setRespond(url => (/preferences/.test(url)
            ? { status: 200, body: { askOnStartup: false, switcherLocation: 'button', masterUserId: ADMIN4, administratorOutsideHousehold: true } }
            : { status: 200, body: {} }));
        env.PP.isHomeRoute = () => false;
        env.PP.checkRoute();
        const asked = env.posts.filter(r => /preferences/.test(r.url)).length;
        ok('a reload on the menu page asks for the preferences', asked === 1, String(asked));
        // The page's ticks ran out before the answer came (a slow answer after a reload).
        env.PP._homesteadTicks = 0;
        env.PP._homesteadHash = '#/mypreferencesmenu';
        await env.settle();
        ok('  the answer marks the administrator outside a household', env.PP._isAdminOutsideHousehold());
        ok('  and the pages are looked at again, so the "Profiles" note is drawn after the answer', env.PP._homesteadHash === null || env.PP._homesteadTicks > 0, env.PP._homesteadHash + ' ' + env.PP._homesteadTicks);
        env.PP.checkRoute();
        env.PP.checkRoute();
        ok('  asked once: settled after the answer', env.posts.filter(r => /preferences/.test(r.url)).length === 1);
        ok('  the administrator gets no household list', env.posts.filter(r => /homestead\/list/.test(r.url)).length === 0);
        ok('the note is drawn while the pages are looked at, after a route change or the answer',
            /if \(onMenu && this\._homesteadTicks > 0 && this\._isAdminOutsideHousehold\(\)\) this\.syncAdminNote\(\);/.test(SRC));

        // The main account, its browser's storage cleared, a reload on the menu page.
        const m = D.loadPlugin(SRC);
        m.sandbox.ApiClient.getCurrentUserId = () => MAIN;
        m.sandbox.window.location.hash = '#/mypreferencesmenu';
        const LIST = [{ ProfileUserId: MAIN, ProfileName: 'Alex', IsMaster: true }, { ProfileUserId: KID, ProfileName: 'Sam', IsMaster: false, ProfileType: 'Restricted' }];
        m.setRespond(url => (/preferences/.test(url)
            ? { status: 200, body: { askOnStartup: false, switcherLocation: 'button', masterUserId: MAIN } }
            : (/homestead\/list/.test(url) ? { status: 200, body: LIST } : { status: 200, body: {} })));
        m.PP.isHomeRoute = () => false;
        m.PP._noteSignedInUser();
        ok('no list in this browser: no account to draw', m.PP._currentAccount() === null);
        m.PP._ensureOwnListing();
        ok('  the list isn\'t asked for before the preferences answer', m.posts.filter(r => /homestead\/list/.test(r.url)).length === 0);
        m.PP.checkRoute();
        await m.settle();
        m.PP._ensureOwnListing();
        await m.settle();
        m.PP._ensureOwnListing();
        ok('  then asked for, once for this account', m.posts.filter(r => /homestead\/list/.test(r.url)).length === 1);
        const a = m.PP._currentAccount();
        ok('  and the main account is drawn again (its menu-page section)', a && a.role === 'main', JSON.stringify(a));
        ok('  with the pages looked at again', m.PP._homesteadHash === null);
        ok('it is asked for from the page sync whenever no account is known', /const account = this\._homesteadAccount;\s*if \(!account\) this\._ensureOwnListing\(\);/.test(SRC));

        // An answer for an account that has since signed out isn't kept.
        const late = D.loadPlugin(SRC);
        let who = MAIN;
        late.sandbox.ApiClient.getCurrentUserId = () => who;
        late.PP._noteSignedInUser();
        late.PP._panicLinkAvailable = false;
        late.setRespond(() => ({ status: 200, body: LIST }));
        late.PP._ensureOwnListing();
        who = '';
        late.PP._noteSignedInUser();
        await late.settle();
        ok('a list that arrives after Sign Out is dropped', late.sandbox.localStorage.getItem('jellyfin_profiles_cached_list') === null);
        // A list without the signed-in account in it isn't kept either.
        const other = D.loadPlugin(SRC);
        other.sandbox.ApiClient.getCurrentUserId = () => 'cccccccccccccccccccccccccccccccc';
        other.PP._noteSignedInUser();
        other.PP._panicLinkAvailable = false;
        other.setRespond(() => ({ status: 200, body: LIST }));
        other.PP._ensureOwnListing();
        await other.settle();
        ok('  nor one without the signed-in account in it', other.sandbox.localStorage.getItem('jellyfin_profiles_cached_list') === null);
        ok('the next account may ask again', /this\._managedBarFor = null;\s*this\._ownListingFor = null;/.test(SRC));
    }

    console.log('\n── Edit Profile\'s Cancel/Save card (1.1.2.3, live 8 Dec) ─────────');
    {
        const rule = sel => { const i = CSS.indexOf(sel + ' {'); return i === -1 ? '' : CSS.slice(i, CSS.indexOf('}', i)); };
        const bar = rule('.create-profile-container > .profile-dialog-actions');
        ok('a whole card: four rounded corners', /border-radius: var\(--jpf-r-lg\);/.test(bar) && !/border-bottom: 0/.test(bar), bar);
        ok('  sticky at the bottom of the scroll box', /position: sticky;/.test(bar) && /bottom: 0;/.test(bar));
        const box = CSS.slice(CSS.indexOf('.create-profile-container {\n    padding-bottom: 12px;'));
        ok('  with 12px under it, while it sticks and at the end', box.length > 0 && /padding-bottom: 12px;/.test(box.slice(0, 300)));
        ok('  and fields hidden in that strip, on the television baselines too', /-webkit-mask-image: linear-gradient\(to top, transparent 12px, #000 12px\);/.test(box.slice(0, 300)) && /\bmask-image: linear-gradient\(to top, transparent 12px, #000 12px\);/.test(box.slice(0, 300)));
    }

    console.log('\n── Homestead\'s own items are never a plugin\'s (1.1.2.4, web review) ──');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const item = (o) => Object.assign(fakeEl(o), {
            textContent: o.text || '',
            querySelectorAll: () => [],
            querySelector: () => null,
            getAttribute: n => (n === 'href' ? o.href || null : null)
        });
        const sw = item({ id: 'jpf-dropdown-switch', classes: ['MuiMenuItem-root', 'MuiButtonBase-root', 'jpf-keep', 'jpf-dropdown-switch'], text: 'Switch Profile' });
        const je = item({ id: 'jellyfinEnhancedUserMenuLink', classes: ['MuiMenuItem-root'], text: 'Jellyfin Enhanced' });
        const drawerOurs = item({ id: 'profiles-sidebar-link', classes: ['navMenuOption'], text: 'Switch Profile' });
        env.sandbox.document.querySelectorAll = sel => (sel === '#app-user-menu .MuiMenuItem-root' ? [sw, je]
            : sel === '.MuiDrawer-root .navMenuOption' ? [drawerOurs] : []);
        const keys = PP._pluginMenuElements().map(i => i.key);
        ok('the dropdown\'s Switch Profile is not learnt as a plugin item', keys.indexOf('dropdown:#jpf-dropdown-switch') === -1 && keys.indexOf('dropdown:#jellyfinEnhancedUserMenuLink') !== -1, JSON.stringify(keys));
        ok('  nor a Homestead element in the side menu', !keys.some(k => /profiles-|jpf-/.test(k)), JSON.stringify(keys));
        PP.markAllowedPluginItems({ allowedMenuItems: ['dropdown:#jellyfinEnhancedUserMenuLink'] });
        ok('a Restricted profile allowed a dropdown item keeps Switch Profile (jpf-keep untouched)', sw.classList.contains('jpf-keep') && je.classList.contains('jpf-keep'));
        PP.markAllowedPluginItems({ allowedMenuItems: [] });
        ok('  and with nothing allowed, Switch Profile is still not hidden by Homestead', sw.classList.contains('jpf-keep'));

        // A browser that learnt it before 1.1.2.4.
        env.sandbox.localStorage.setItem(PP.PLUGIN_ITEMS_KEY, JSON.stringify({
            'dropdown:#jpf-dropdown-switch': { name: 'Switch Profile', plugin: '', where: 'dropdown', seen: Date.now() },
            'dropdown:#jellyfinEnhancedUserMenuLink': { name: 'Jellyfin Enhanced', plugin: 'Jellyfin Enhanced', where: 'dropdown', seen: Date.now() }
        }));
        const known = PP.readPluginMenuItems();
        ok('one learnt before is dropped', !known['dropdown:#jpf-dropdown-switch'] && !!known['dropdown:#jellyfinEnhancedUserMenuLink']);
        const html = PP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: ['dropdown:#jpf-dropdown-switch', 'menu:.jpf-menu-switch'] });
        ok('Extra menu items never offers Switch Profile, even one saved as allowed', !/jpf-dropdown-switch|jpf-menu-switch/.test(html) && /jellyfinEnhancedUserMenuLink/.test(html), html.slice(0, 300));

        const kid = D.loadPlugin(SRC);
        kid.sandbox.ApiClient.getCurrentUserId = () => KID;
        kid.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([{ profileUserId: MAIN, profileName: 'Alex', isMaster: true },
            { profileUserId: KID, profileName: 'Sam', isMaster: false, profileType: 'Restricted', allowedMenuItems: ['dropdown:#jpf-dropdown-switch'] }]));
        ok('a saved Switch Profile key doesn\'t count as a dropdown item allowed', kid.PP._hasAllowedDropdownItems() === false);
        ok('the menu-page scan already left Homestead\'s rows out', /\/jpf-\|profiles-\/\.test\(\(el\.className/.test(SRC));
    }

    console.log('\n── The managed-session bar is above Jellyfin\'s header (1.1.2.4) ─');
    {
        const block = sel => { const i = CSS.indexOf(sel); return i === -1 ? '' : CSS.slice(i, CSS.indexOf('}', i)); };
        const bar = block('.jpf-managed-bar {');
        ok('one line, always 44px', /height: 44px;/.test(bar) && !/min-height/.test(bar) && /flex-wrap: nowrap;/.test(bar), bar);
        ok('  its text cut short on a narrow screen, Done never', /text-overflow: ellipsis;/.test(block('.jpf-managed-text {')) && /flex-shrink: 0;/.test(CSS.slice(CSS.indexOf('.jpf-managed-text {'))));
        ok('12.4\'s header (a fixed MUI AppBar) and the legacy one move down by the bar\'s height',
            /html\.jpf-managed-session \.skinHeader,\s*html\.jpf-managed-session \.MuiAppBar-positionFixed \{\s*top: 44px !important;/.test(CSS));
        ok('  and the page with them', /html\.jpf-managed-session body \{\s*padding-top: 44px;/.test(CSS));
        ok('  and a docked side menu', /html\.jpf-managed-session \.MuiDrawer-docked \.MuiDrawer-paper \{\s*top: 44px;\s*height: calc\(100% - 44px\);/.test(CSS));
    }

    console.log('\n── Done after "Change <name>\'s settings" (1.1.2.5, owner 8 Dec) ──');
    {
        const MANAGED_TOKEN = 'managed-tok';
        const OWN_TOKEN = 'own-tok';
        const OWN_INFO = JSON.stringify({ profileId: MAIN, profileName: 'Alex' });
        const setup = (answerUsers) => {
            const e = D.loadPlugin(SRC);
            const PP = e.PP;
            let cur = KID;
            let tok = MANAGED_TOKEN;
            e.sandbox.ApiClient.getCurrentUserId = () => cur;
            e.sandbox.ApiClient.accessToken = () => tok;
            e.sandbox.ApiClient.setAuthenticationInfo = (t2, u) => { tok = t2; cur = u; };
            e.sandbox.sessionStorage.setItem(PP.MANAGED_KEY, JSON.stringify({
                profileId: KID, profileName: 'Sam', token: MANAGED_TOKEN,
                returnUserId: MAIN, returnInfo: OWN_INFO
            }));
            // 1.1.10: the token to return with is this page's memory (or the tab's kept session).
            PP._managedReturn = { userId: MAIN, token: OWN_TOKEN };
            const order = [];
            e.setRespond((url, body) => {
                order.push(url);
                if (/^Users\//.test(url)) return answerUsers;
                return { status: 204, body: '' };
            });
            let reloaded = 0;
            PP.reloadAtHome = () => { reloaded++; };
            PP.updateStoredCredentials = () => true;
            return { e, PP, order, reloaded: () => reloaded, who: () => [cur, tok] };
        };

        const a = setup({ status: 200, body: { Id: MAIN } });
        await a.PP.endManagedSettings();
        await a.e.settle();
        const endCall = a.e.posts.find(r => /manage\/end/.test(r.url));
        ok('Done ends the managed session on the server with its own token (signed out there: tests/cs/restricted)',
            !!endCall && /managed-tok/.test(JSON.stringify(endCall.init.headers || {})), JSON.stringify(endCall && endCall.init.headers));
        ok('  before the own session is checked and put back', a.order.indexOf('plugins/homestead/manage/end') === 0 && /^Users\//.test(a.order[1] || ''), JSON.stringify(a.order));
        ok('  the own session is checked with its own token', /own-tok/.test(JSON.stringify((a.e.posts.find(r => /^Users\//.test(r.url)) || {}).init.headers || {})));
        ok('back in the own session (credentials), the managed state gone', a.who()[0] === MAIN && a.who()[1] === OWN_TOKEN && a.e.sandbox.sessionStorage.getItem(a.PP.MANAGED_KEY) === null);
        ok('  marked as the session in use, so the reloaded page shows no Who\'s Watching', a.PP.isProfileSessionActive() && a.PP._sessionGet(a.PP.config.activeSessionKey) === OWN_TOKEN
            && a.PP._sessionGet('jellyfin_profiles_active_info') === OWN_INFO);
        const mark = JSON.parse(a.e.sandbox.sessionStorage.getItem(a.PP.MANAGED_RETURN_KEY) || 'null');
        ok('  and told to land on the profile\'s Edit Profile (no token in the mark)', mark && mark.profileId === KID && mark.userId === MAIN && !/tok/.test(JSON.stringify(mark)), JSON.stringify(mark));
        ok('  one reload', a.reloaded() === 1);

        // The own session has ended (401), or the check fails: Who's Watching, as before.
        for (const [label, answer] of [['ended (401)', { status: 401, body: '' }], ['unreachable (500)', { status: 500, body: '' }]]) {
            const b = setup(answer);
            await b.PP.endManagedSettings();
            await b.e.settle();
            ok('own session ' + label + ': Who\'s Watching, as before (no session marked, no landing)',
                !b.PP.isProfileSessionActive() && b.e.sandbox.sessionStorage.getItem(b.PP.MANAGED_RETURN_KEY) === null && b.reloaded() === 1
                && !!b.e.posts.find(r => /manage\/end/.test(r.url)));
        }
        // The tab no longer holds it (closed and reopened): nothing to return to.
        const c = setup({ status: 200, body: {} });
        c.e.sandbox.sessionStorage.removeItem(c.PP.MANAGED_KEY);
        c.PP._managedRaw = undefined;
        await c.PP.endManagedSettings();
        ok('no managed state in the tab: Who\'s Watching, as before', !c.PP.isProfileSessionActive() && c.e.sandbox.sessionStorage.getItem(c.PP.MANAGED_RETURN_KEY) === null && c.reloaded() === 1);

        // The reloaded page.
        const land = (markObj, who) => {
            const e = D.loadPlugin(SRC);
            e.sandbox.ApiClient.getCurrentUserId = () => who;
            e.sandbox.sessionStorage.setItem(e.PP.MANAGED_RETURN_KEY, JSON.stringify(markObj));
            e.PP.readMasterState = () => ({ masterUserId: MAIN, token: OWN_TOKEN });
            let opened = 0;
            e.PP.handleBubbleClick = () => { opened++; };
            const early = e.PP._landAfterManaged();
            if (early || opened) return { e, r: 'opened before Jellyfin drew its page', opened, left: null };
            e.PP._viewShowFired = true;
            const r = e.PP._landAfterManaged();
            return { e, r, opened, left: e.sandbox.sessionStorage.getItem(e.PP.MANAGED_RETURN_KEY) };
        };
        const l1 = land({ profileId: KID, userId: MAIN, at: Date.now() }, MAIN);
        ok('the reloaded page opens Manage Profiles at the profile\'s Edit Profile', l1.r === true && l1.opened === 1 && l1.e.PP.isManageMode === true && l1.e.PP._landOnEdit === KID);
        ok('  the mark stays until Edit Profile is open (a page loaded again tries again)', l1.left !== null);
        l1.e.PP.showEditProfileModal = () => {};
        l1.e.PP._openLandingEdit([{ profileUserId: KID, isMaster: false }]);
        ok('  and goes once it is', l1.e.sandbox.sessionStorage.getItem(l1.e.PP.MANAGED_RETURN_KEY) === null);
        ok('a list request that doesn\'t get through forgets nothing and lets the landing try again',
            /if \(err && err\.name === 'TypeError' && \/fetch\|network\|load failed\/i\.test\(String\(err\.message \|\| ''\)\)\) \{[\s\S]{0,200}this\._switcherOpen = false;\s*if \(this\._landOnEdit\) \{ this\._landOnEdit = null; this\.isManageMode = false; this\._managedReturnDone = false; \}\s*return;/.test(SRC));
        ok('  with no PIN to get there; the first Save asks for the household PIN once', l1.e.PP._pinOnSave === true);
        const l2 = land({ profileId: KID, userId: MAIN, at: Date.now() - 10 * 60000 }, MAIN);
        ok('a mark from long ago: nothing opens, and it is dropped', l2.r === false && l2.opened === 0 && l2.left === null);
        const l3 = land({ profileId: KID, userId: MAIN, at: Date.now() }, 'eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee');
        ok('another account signed in: nothing opens, and it is dropped', l3.r === false && l3.opened === 0 && l3.left === null);
        const l4 = land({ profileId: KID, userId: MAIN, at: Date.now() }, '');
        ok('nobody signed in yet: the mark waits', l4.r === false && l4.left !== null);
        ok('  and nothing opens before Jellyfin has drawn its first page, nor on home.html, which Jellyfin loads again as home (staging: the list was cut off)',
            /if \(!current \|\| !this\._viewShowFired \|\| \/home\\\.html\/\.test\(window\.location\.hash \|\| ''\)\) return false;/.test(SRC));
        ok('a list request cut off by the page going doesn\'t forget the household\'s main account', /if \(this\._pageLeaving\) return;[\s\S]{0,900}console\.error\("Failed to load sub-profiles:"/.test(SRC)
            && /addEventListener\('pagehide', \(\) => \{ this\._pageLeaving = true; \}\)/.test(SRC));
        // Run, not read: 1.1.2.5's version of this named a list that wasn't in scope and threw.
        {
            const g = D.loadPlugin(SRC);
            let opened = null;
            g.PP.showEditProfileModal = (p) => { opened = p.profileUserId; };
            const LIST = [{ profileUserId: MAIN, isMaster: true }, { profileUserId: KID, isMaster: false }];
            g.PP._landOnEdit = KID; g.PP.isManageMode = true;
            ok('Manage Profiles, once drawn, opens that profile\'s Edit Profile', g.PP._openLandingEdit(LIST) === true && opened === KID && g.PP._landOnEdit === null);
            g.PP._landOnEdit = KID; g.PP.isManageMode = false; opened = null;
            ok('  not on Who\'s Watching (not Manage Profiles), and the mark is used up', g.PP._openLandingEdit(LIST) === false && opened === null && g.PP._landOnEdit === null);
            ok('  called by renderOverlayContent with the list it drew', /this\.fitGateToScreen\(overlay\);\s*this\._openLandingEdit\(allProfiles\);/.test(SRC));
        }
        ok('the route check lands before it would ask who\'s watching', /this\._landAfterManaged\(\)\) \{[\s\S]{0,200}\}\s*\}\s*if \(gateable && !skipReveal\) \{[\s\S]{0,200}this\.shouldAskOnStartup\(\)/.test(SRC));
        ok('Save asks for the household PIN first when it went with the reloads', /if \(this\._pinOnSave && !this\.masterPin\) \{\s*this\._askHouseholdPin\(/.test(SRC));
        ok('the start remembers the profile session Who\'s Watching set aside', /const prior = this\._resumeState && !this\._resumeState\.closeOnly \? this\._resumeState : null;[\s\S]{0,900}returnInfo: prior && prior\.info \? prior\.info : null/.test(SRC));
    }

    console.log('\n── Review round 1, the rest (1.1.3) ─────────────────────────────');
    {
        // 6. Extra menu items from the household's other browsers.
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        PP._pluginMenuElements = () => [
            { el: fakeEl({}), key: 'drawer:.je-nav-bookmarks-item', name: 'Bookmarks', plugin: 'Jellyfin Enhanced', where: 'drawer' }
        ];
        PP.discoverPluginMenuItems();
        PP.discoverPluginMenuItems();
        const reports = env.posts.filter(r => /household\/menu-items/.test(r.url));
        const mg = D.loadPlugin(SRC);
        mg.PP.managedSession = () => ({ profileId: KID, token: 'managed' });
        mg.PP._pluginMenuElements = PP._pluginMenuElements;
        mg.PP.discoverPluginMenuItems();
        ok('  never from a managed session (its token may not report: 403; review round 2)', !mg.posts.some(r => /household\/menu-items/.test(r.url)));
        ok('6. a browser tells the server what it sees, once per page per item', reports.length === 1 && reports[0].body.Items[0].Key === 'drawer:.je-nav-bookmarks-item'
            && reports[0].body.Items[0].Where === 'drawer', JSON.stringify(reports.map(r => r.body)));
        PP.mergeHouseholdMenuItems([
            { Key: 'menu:#customTabsLink', Name: 'Custom Tabs', Plugin: 'Custom Tabs', Where: 'menu' },
            { Key: 'dropdown:#jpf-dropdown-switch', Name: 'Switch Profile', Plugin: '', Where: 'dropdown' },
            { Key: 'drawer:.je-nav-recommendations-item', Name: 'Discover', Plugin: 'Jellyfin Enhanced', Where: 'drawer' }
        ]);
        const known = PP.readPluginMenuItems();
        ok('  Edit Profile lists the household\'s items too (Homestead\'s and Seerr\'s left out)', !!known['menu:#customTabsLink'] && !!known['drawer:.je-nav-bookmarks-item']
            && !known['dropdown:#jpf-dropdown-switch'] && !known['drawer:.je-nav-recommendations-item'], JSON.stringify(Object.keys(known)));
        ok('  asked for when Edit Profile opens (a profile, not the main account\'s own)', /profile\.isMaster \? Promise\.resolve\(null\) : fetch\(apiClient\.getUrl\('plugins\/homestead\/household\/menu-items'\)/.test(SRC)
            && /this\.mergeHouseholdMenuItems\(menuItems\);/.test(SRC));

        // 8a. Escape on Who's Watching, and the marker kept while it's open.
        ok('8a. Escape clicks Who\'s Watching\'s Cancel, only where that Cancel is on screen',
            /if \(e\.key === 'Escape' \|\| e\.key === 'Esc' \|\| e\.keyCode === 27\) \{\s*const cancel = surface\.id === 'profiles-gate-overlay'[\s\S]{0,160}querySelector\('#profiles-resume-btn'\)[\s\S]{0,160}cancel\.click\(\);/.test(SRC));
        const m = D.loadPlugin(SRC);
        m.PP._sessionSet(m.PP.config.activeSessionKey, 'tok');
        m.PP.interceptHomeAndShowProfiles = () => {};
        m.PP.handleBubbleClick();
        ok('  opening it keeps the profile session marked (a reload isn\'t the startup gate)', m.PP.isProfileSessionActive() && m.PP._switcherOpen === true && m.PP._resumeState && m.PP._resumeState.token === 'tok');
        m.PP.removeProfileOverlay();
        ok('  and closing it clears the open flag', m.PP._switcherOpen === false);
        ok('  nor draws the startup gate while the switcher is opening (its list still loading: Done\'s landing lost to it on staging)',
            /this\.shouldAskOnStartup\(\)\s*&& !this\.isProfileSessionActive\(\)\s*&& !this\._switcherOpen\s*&& !this\._reloading\s*&& !document\.getElementById\('profiles-gate-overlay'\)/.test(SRC));
        ok('  the route check doesn\'t take an open switcher down as a stuck gate', /if \(!this\._reloading && !this\._switcherOpen\s*&& document\.getElementById\('profiles-gate-overlay'\) && this\.isProfileSessionActive\(\)\)/.test(SRC));

        // 8b. Administrator routes only for administrators.
        const b = D.loadPlugin(SRC);
        b.sandbox.ApiClient.getCurrentUser = () => Promise.resolve({ Policy: { IsAdministrator: false } });
        b.PP.monitorAndHideShadowProfiles();
        await b.settle();
        ok('8b. a profile on a "users" page asks no administrator route', !b.posts.some(r => /admin\/mappings/.test(r.url)));
        const b2 = D.loadPlugin(SRC);
        b2.sandbox.ApiClient.getCurrentUser = () => Promise.resolve({ Policy: { IsAdministrator: true } });
        b2.setRespond(() => ({ status: 200, body: { SubProfiles: [] } }));
        b2.PP.monitorAndHideShadowProfiles();
        await b2.settle();
        ok('  an administrator does, with its own token', b2.posts.some(r => /admin\/mappings/.test(r.url) && /tok/.test(JSON.stringify(r.init.headers || {}))));
        ok('  and only the one administrator route is called by the web', (SRC.match(/homestead\/admin\//g) || []).length === 1);

        // 8d. "household PIN" wherever the user reads it.
        const d = D.loadPlugin(SRC);
        const en = (k) => { const mm = new RegExp("'" + k.replace('.', '\\.') + "': '([^']*)'").exec(SRC); return mm ? mm[1] : ''; };
        ok('8d. the PIN pad and its error say "household PIN": in English', en('pin.enterMasterPin') === 'Enter the household PIN' && /household PIN/.test(en('pin.incorrectMasterPin')));
        const fs2 = require('fs');
        const langs = fs2.readdirSync(path.join(L.ROOT, 'Web', 'i18n')).filter(f => /\.json$/.test(f));
        const masterish = { ca: /principal/i, es: /principal/i, fr: /principal/i, pl: /główn/i, tr: /^Ana /i };
        const bad = langs.filter(f => { const j = JSON.parse(fs2.readFileSync(path.join(L.ROOT, 'Web', 'i18n', f), 'utf8')); const re = masterish[f.replace('.json', '')]; return re && (re.test(j['pin.enterMasterPin']) || re.test(j['pin.incorrectMasterPin'])); });
        ok('  in every language file', langs.length >= 5 && bad.length === 0, bad.join(','));
        ok('  a server "Master PIN" message is shown in those words', d.PP._pinWording('Invalid Master PIN code.') === 'Incorrect household PIN. Please try again.' && d.PP._pinWording('Something else') === 'Something else');
        const dash = fs2.readFileSync(path.join(L.ROOT, 'Web', 'profilesDashboard.html'), 'utf8');
        // 1.1.19: the settings page's only PIN wording was the removed "Require the
        // household PIN to add a profile" box; it must still never say "Master PIN".
        ok('  and on the settings page', !/Master PIN/.test(dash));

        // 8e. The letter avatar on Jellyfin's user button.
        const e2 = D.loadPlugin(SRC);
        const attrs = {}; const props = {};
        const avatar = {
            hasAttribute: n => n in attrs, getAttribute: n => (n in attrs ? attrs[n] : null),
            setAttribute: (n, v) => { attrs[n] = String(v); }, removeAttribute: n => { delete attrs[n]; },
            querySelector: () => null,
            style: { setProperty: (n, v) => { props[n] = v; }, removeProperty: n => { delete props[n]; }, getPropertyValue: n => props[n] || '' }
        };
        const btn = { querySelector: sel => (sel === '.MuiAvatar-root' ? avatar : null) };
        e2.PP._syncMuiUserButton(btn, { name: 'Sam', picture: null, initial: 'S', color: '#e53935' });
        ok('8e. no picture: its letter on its colour, by attribute and custom property only', attrs['data-jpf-initial'] === 'S' && props['--jpf-initial-color'] === '#e53935');
        e2.PP._syncMuiUserButton(btn, { name: 'Sam', picture: '/plugins/homestead/image/x?k=1', initial: 'S', color: '#e53935' });
        ok('  a picture: the letter goes', !('data-jpf-initial' in attrs) && !!attrs['data-jpf-picture']);
        ok('  drawn by CSS: the avatar\'s children hidden, the letter by ::after', /\.MuiAvatar-root\[data-jpf-initial\] > \* \{\s*visibility: hidden;/.test(CSS) && /\.MuiAvatar-root\[data-jpf-initial\]::after \{\s*content: attr\(data-jpf-initial\);/.test(CSS));

        // 8f. The dropdown opens on Switch profile. 1.1.5: run, not read. Jellyfin's menu is
        // keepMounted, so the move has to happen when MUI focuses its first item on opening.
        {
            const f = D.loadPlugin(SRC);
            const list = { contains: n => n === profileItem || n === oursItem || n === list };
            const oursItem = { id: 'jpf-dropdown-switch', parentNode: list, focus: () => { moved++; } };
            const profileItem = { parentNode: list };
            oursItem.nextElementSibling = profileItem;
            let moved = 0;
            let later = null;
            f.sandbox.setTimeout = (fn) => { later = fn; return 1; };
            f.sandbox.document.getElementById = id => (id === 'jpf-dropdown-switch' ? oursItem : null);
            f.sandbox.document.activeElement = profileItem;
            const opened = f.PP._onDropdownFocus({ target: profileItem, relatedTarget: { outside: true } });
            ok('8f. the menu opening on MUI\'s first item moves focus to Switch profile at once, in the focus event (1.1.7: read at 50 ms)', opened === true && moved === 1);
            if (later) later();
            ok('  and again once MUI has settled (30 ms)', moved === 2);
            later = null; moved = 0;
            // 1.1.7: for a moment after opening, MUI putting focus back on its item (Firefox) is moved again.
            ok('  MUI refocusing its item just after opening, no key pressed: moved again (Firefox, 1.1.7)', f.PP._onDropdownFocus({ target: profileItem, relatedTarget: oursItem }) === true && (later && (later(), true)) && moved === 2);
            later = null; moved = 0;
            f.PP._dropdownKeyed = true;
            ok('  not a move within the menu once a key is pressed (the user\'s own arrow keys)', f.PP._onDropdownFocus({ target: profileItem, relatedTarget: oursItem }) === false && moved === 0);
            f.PP._dropdownKeyed = false;
            ok('  no fixed window: MUI refocusing its item seconds later, nothing pressed, is still moved (ElegantFin on, read at 2.25 s)',
                f.PP._onDropdownFocus({ target: profileItem, relatedTarget: oursItem }) === true && moved === 1 && !/DROPDOWN_OPENING_MS/.test(SRC));
            later = null; moved = 0;
            f.PP._dropdownOpening = false;
            ok('  nor a move inside a menu that was never seen opening', f.PP._onDropdownFocus({ target: profileItem, relatedTarget: oursItem }) === false && moved === 0);
            ok('  a pointer press in the menu ends it too (a click on an item is the person\'s)', /document\.addEventListener\('pointerdown', acted, true\);/.test(SRC)
                && /document\.addEventListener\('mousedown', acted, true\);/.test(SRC) && /document\.addEventListener\('keydown', acted, true\);/.test(SRC));
            const settingsItem = { parentNode: list };
            const list2 = list.contains;
            list.contains = n => list2(n) || n === settingsItem;
            ok('  also when MUI focuses another of its items on opening (Settings, as on staging)', f.PP._onDropdownFocus({ target: settingsItem, relatedTarget: { outside: true } }) === true);
            ok('  never focus outside the menu', f.PP._onDropdownFocus({ target: { elsewhere: true }, relatedTarget: null }) === false);
            f.sandbox.document.activeElement = { elsewhere: true };
            later = null; moved = 0;
            f.PP._onDropdownFocus({ target: profileItem, relatedTarget: null });
            if (later) later();
            ok('  and not if focus has already gone elsewhere by then', moved === 0);
            ok('  bound once, on focusin in the capture phase, when the item is put in, with a key ending the opening moment', /document\.addEventListener\('focusin', \(e\) => this\._onDropdownFocus\(e\), true\);/.test(SRC) && /this\._dropdownKeyed = true;/.test(SRC)
                && /list\.insertBefore\(item, list\.firstChild\);\s*this\._bindDropdownFocus\(\);/.test(SRC));
        }
    }

    console.log('\n── Plugin tabs in the header and side menu (1.1.5, review round 2) ─');
    {
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const link = (href, text, extra) => Object.assign({
            tagName: 'A', id: (extra && extra.id) || '', className: '', classList: { contains: () => false, add() {}, remove() {}, toggle() {}, [Symbol.iterator]: function* () {} },
            textContent: text, querySelectorAll: () => [], querySelector: () => null,
            getAttribute: n => (n === 'href' ? href : n === 'target' ? ((extra && extra.target) || null) : n === 'aria-haspopup' ? ((extra && extra.haspopup) || null) : null)
        }, extra || {});
        ok('Jellyfin\'s own: home, Favorites (tab 1), a library, a core page, an administrator\'s menu link',
            PP._isJellyfinNavLink(link('#/home', 'Home')) && PP._isJellyfinNavLink(link('#/home?tab=1', 'Favorites'))
            && PP._isJellyfinNavLink(link('#/movies?topParentId=abc&collectionType=movies', 'Movies'))
            && PP._isJellyfinNavLink(link('#/dashboard', 'Dashboard'))
            && PP._isJellyfinNavLink(link('https://wiki.example/', 'Wiki', { target: '_blank' })));
        ok('  and the header\'s logo and server name, home as "#/" (1.1.7: 1.1.5 hid it from kids1)', PP._isJellyfinNavLink(link('#/', '8d124dca463f')) && PP._isJellyfinNavLink(link('#!/', 'Server')));
        env.sandbox.localStorage.setItem(PP.PLUGIN_ITEMS_KEY, JSON.stringify({ 'header:#/': { name: '8d124dca463f', plugin: '', where: 'header', seen: Date.now() }, 'tab:2': { name: 'Review Tab', plugin: '', where: 'tab', seen: Date.now() } }));
        ok('the switcher row says only what is left to choose (1.1.7)', /'settings\.switcherStyleBody': "Whether Who's Watching opens when you start the app\.",/.test(SRC)
            && /'settings\.switcherStyleTitle': "Who's Watching on start",/.test(SRC) && !/'Switcher Style'/.test(SRC)
            && !/Where you reach this screen from/.test(SRC));
        ok('  a "header:#/" 1.1.5 learnt is never offered again', !PP.readPluginMenuItems()['header:#/'] && !!PP.readPluginMenuItems()['tab:2'] && PP._isHomesteadKey('drawer:#/'));
        ok('  a home tab beyond Jellyfin\'s two, or any other address, is a plugin\'s',
            !PP._isJellyfinNavLink(link('#/home?tab=2', 'Review Tab')) && !PP._isJellyfinNavLink(link('#/someplugin', 'Thing'))
            && PP._homeTabOf('#/home?tab=2') === 2 && PP._homeTabOf('#/home.html?foo=1&tab=3') === 3 && PP._homeTabOf('#/movies') === null);

        // The header (Custom Tabs' clone after Jellyfin's links), the side menu and the home tabs.
        const fav = link('#/home?tab=1', 'Favourites');
        const movies = link('#/movies?topParentId=abc', 'Movies');
        const more = link('', 'More', { tagName: 'BUTTON', haspopup: 'true' });
        const review = link('#/home?tab=2', 'Review Tab', { id: 'customTabButton_0' });
        const other = link('#/someplugin', 'Plugin Page', { id: 'somePluginLink' });
        const drawerReview = { tagName: 'LI', classList: { contains: () => false }, querySelector: s => (s === 'a' ? link('#/home?tab=2', 'Review Tab', { id: 'customTabDrawerButton_0' }) : null), textContent: 'Review Tab' };
        const drawerHome = { tagName: 'LI', classList: { contains: () => false }, querySelector: s => (s === 'a' ? link('#/home', 'Home') : null) };
        const heading = { tagName: 'LI', classList: { contains: () => false }, querySelector: () => null };
        env.sandbox.document.querySelector = sel => (sel === 'header.MuiAppBar-root .MuiToolbar-root .MuiStack-root' ? { children: [fav, movies, more, review, other] }
            : sel === '.MuiDrawer-paper ul.MuiList-root' ? { children: [drawerHome, heading, drawerReview] } : null);
        env.sandbox.document.querySelectorAll = () => [];
        PP.isHomeRoute = () => false;
        const found = PP._pluginMenuElements();
        const keys = found.map(i => i.key + '@' + i.where);
        ok('Custom Tabs\' tab is found in the header and the side menu, one key for both (tab:2)',
            keys.filter(k => k === 'tab:2@tab').length === 2, JSON.stringify(keys));
        ok('  another plugin\'s header link too', keys.indexOf('header:#somePluginLink@header') !== -1, JSON.stringify(keys));
        ok('  never Jellyfin\'s own (Favorites, a library, More, Home, a heading)', found.length === 3, JSON.stringify(keys));
        ok('  named as shown', found[0].name === 'Review Tab', found[0].name);

        // A Restricted profile: hidden unless allowed.
        const cls = () => { const set = new Set(); return { add: c => set.add(c), remove: c => set.delete(c), contains: c => set.has(c), toggle: (c, on) => { if (on) set.add(c); else set.delete(c); return on; } }; };
        const items = [{ el: { classList: cls(), closest: () => null }, key: 'tab:2', nav: true }, { el: { classList: cls(), closest: () => null }, key: 'header:#somePluginLink', nav: true }];
        PP._pluginMenuElements = () => items;
        PP.markAllowedPluginItems({ allowedMenuItems: ['tab:2'] });
        ok('a Restricted profile: every such item is marked, the allowed tab kept', items.every(i => i.el.classList.contains('jpf-plugin-item'))
            && items[0].el.classList.contains('jpf-keep') && !items[1].el.classList.contains('jpf-keep'));
        ok('  hidden by styles.css unless kept, and a plugin home-tab link even before the script looks',
            /html\.jpf-household-restricted \.jpf-plugin-item:not\(\.jpf-keep\),\s*html\.jpf-household-restricted a\[href\^="#\/home\?tab="\]:not\(\[href="#\/home\?tab=0"\]\):not\(\[href="#\/home\?tab=1"\]\):not\(\.jpf-keep\),/.test(CSS));

        // Its address typed in.
        let went = null;
        env.sandbox.window.location.href = 'https://jf.local/web/#/home?tab=2';
        env.sandbox.window.location.replace = (u) => { went = u; };
        ok('a hidden home tab typed in goes back to home', PP._blockHiddenTab({ allowedMenuItems: [] }, '#/home?tab=2') === true && went === 'https://jf.local/web/#/home');
        went = null;
        ok('  an allowed one opens', PP._blockHiddenTab({ allowedMenuItems: ['tab:2'] }, '#/home?tab=2') === false && went === null);
        ok('  and Jellyfin\'s own tabs always', PP._blockHiddenTab({ allowedMenuItems: [] }, '#/home?tab=1') === false && went === null);
        ok('the route check blocks it for a Restricted profile before drawing anything', /if \(this\._restrictedSeen && this\._blockHiddenTab\(account, h\)\) return;/.test(SRC));
        ok('Extra menu items says where: Home tab, Header', /item\.where === 'tab' \? t\('menuItems\.whereTab'\)/.test(SRC) && /item\.where === 'header' \? t\('menuItems\.whereHeader'\)/.test(SRC));
    }

    console.log('\n── 1.1.7 (review of 1.1.5): the drawer tab, stale items, Forget ───');
    {
        // 1. An allowed tab in the side menu: the row and its link are both kept.
        const env = D.loadPlugin(SRC);
        const PP = env.PP;
        const cls = () => { const set = new Set(); return { add: c => set.add(c), remove: c => set.delete(c), contains: c => set.has(c), toggle: (c, on) => { if (on) set.add(c); else set.delete(c); return on; } }; };
        const anchorOf = (href, id) => ({ tagName: 'A', id, className: '', classList: cls(), textContent: 'Review Tab', querySelectorAll: () => [], querySelector: () => null,
            getAttribute: n => (n === 'href' ? href : null) });
        const drawerLink = anchorOf('#/home?tab=2', 'customTabDrawerButton_0');
        const drawerRow = { tagName: 'LI', classList: cls(), closest: () => null, querySelector: s => (s === 'a' ? drawerLink : null), textContent: 'Review Tab' };
        const headerLink = Object.assign(anchorOf('#/home?tab=2', 'customTabButton_0'), { closest: () => null });
        env.sandbox.document.querySelector = sel => (sel === 'header.MuiAppBar-root .MuiToolbar-root .MuiStack-root' ? { children: [headerLink] }
            : sel === '.MuiDrawer-paper ul.MuiList-root' ? { children: [drawerRow] } : null);
        env.sandbox.document.querySelectorAll = () => [];
        PP.isHomeRoute = () => false;
        const found = PP._pluginMenuElements();
        ok('1. the side menu\'s tab row carries its link (the header\'s is the link itself)', found.length === 2 && found[1].el === drawerRow && found[1].link === drawerLink && !found[0].link,
            JSON.stringify(found.map(i => i.key + '@' + i.where)));
        PP.markAllowedPluginItems({ allowedMenuItems: ['tab:2'] });
        ok('  allowed (tab:2): the header link, the drawer row AND its link get jpf-keep, so the tab-link rule doesn\'t hide it',
            headerLink.classList.contains('jpf-keep') && drawerRow.classList.contains('jpf-keep') && drawerLink.classList.contains('jpf-keep'));
        PP.markAllowedPluginItems({ allowedMenuItems: [] });
        ok('  not allowed: neither is kept', !drawerRow.classList.contains('jpf-keep') && !drawerLink.classList.contains('jpf-keep') && !headerLink.classList.contains('jpf-keep'));

        // 3. Stale items: 30 days listed, Forget, allowed ones kept.
        const DAY = 24 * 3600000;
        const st = D.loadPlugin(SRC);
        const SP = st.PP;
        st.sandbox.localStorage.setItem(SP.PLUGIN_ITEMS_KEY, JSON.stringify({
            'tab:2': { name: 'Review Tab', plugin: '', where: 'tab', seen: Date.now() - 31 * DAY },
            'drawer:.je-nav-bookmarks-item': { name: 'Bookmarks', plugin: 'Jellyfin Enhanced', where: 'drawer', seen: Date.now() - 2 * DAY },
            'menu:#old': { name: 'Old', plugin: '', where: 'menu' }
        }));
        const known = SP.readPluginMenuItems();
        ok('3. Edit Profile lists only items seen in the last 30 days', !known['tab:2'] && !!known['drawer:.je-nav-bookmarks-item'], JSON.stringify(Object.keys(known)));
        ok('  1.1.9: one stored before 1.1.7 (no time) is kept and stamped now, not dropped', !!known['menu:#old']
            && Date.now() - JSON.parse(st.sandbox.localStorage.getItem(SP.PLUGIN_ITEMS_KEY))['menu:#old'].seen < 60000);
        const html = SP.renderMenuItemsSection({ profileName: 'Sam', allowedMenuItems: ['tab:2', 'drawer:.je-nav-bookmarks-item'] });
        ok('  an allowed item no longer listed isn\'t shown, and is kept (data-kept)', !/data-key="tab:2"/.test(html)
            && /data-kept="\[&quot;tab:2&quot;\]"/.test(html), html.slice(0, 600));
        ok('  each listed item has a Forget button, named for it', /class="jpf-menu-item-forget[^"]*" data-key="drawer:\.je-nav-bookmarks-item" aria-label="Forget Bookmarks">Forget<\/button>/.test(html));
        ok('  and the section says only recent items are listed', /Only items seen in the last 30 days are listed\. One that's allowed stays allowed\./.test(html));
        const inputs = [{ checked: true, getAttribute: () => 'drawer:.je-nav-bookmarks-item' }];
        const box = { querySelectorAll: () => inputs, getAttribute: n => (n === 'data-kept' ? '["tab:2"]' : null) };
        ok('  Save sends the ticked ones and the kept ones', JSON.stringify(SP.readAllowedMenuItems({ querySelector: s => (s === '#edit-menu-items' ? box : null) })) === '["drawer:.je-nav-bookmarks-item","tab:2"]');

        // Discovery stamps the time; the server's list is the household's.
        SP._pluginMenuElements = () => [{ el: fakeEl({}), key: 'drawer:.je-nav-bookmarks-item', name: 'Bookmarks', plugin: 'Jellyfin Enhanced', where: 'drawer' }];
        SP.discoverPluginMenuItems();
        const raw = JSON.parse(st.sandbox.localStorage.getItem(SP.PLUGIN_ITEMS_KEY));
        ok('  a browser that sees an item stamps it (seen, now)', Date.now() - raw['drawer:.je-nav-bookmarks-item'].seen < 60000);
        SP.mergeHouseholdMenuItems([{ Key: 'menu:#customTabsLink', Name: 'Custom Tabs', Plugin: 'Custom Tabs', Where: 'menu', LastSeen: new Date(Date.now() - 3 * DAY).toISOString() }]);
        const after = SP._readAllPluginMenuItems();
        ok('  the server\'s list is merged with its times; a local item it doesn\'t have goes, unless just seen here',
            !!after['menu:#customTabsLink'] && Math.abs(after['menu:#customTabsLink'].seen - (Date.now() - 3 * DAY)) < 60000
            && !!after['drawer:.je-nav-bookmarks-item'] && !after['tab:2'], JSON.stringify(after));
        SP.mergeHouseholdMenuItems(null);
        ok('  no answer from the server (offline): nothing is removed', !!SP._readAllPluginMenuItems()['menu:#customTabsLink']);

        // Forget.
        st.posts.length = 0;
        st.setRespond(() => ({ status: 204, body: '' }));
        const me = SP.normalizeGuid('main');
        SP._writePerAccount(SP.MENU_REPORTED_KEY, me, { 'menu:#customTabsLink': { sig: 'Custom Tabs|Custom Tabs|menu', at: Date.now() } });
        await SP.forgetMenuItem('menu:#customTabsLink', 'tok');
        const sent = st.posts.find(r => /forget/.test(r.url));
        const forgot = sent && { url: sent.url, body: sent.body, method: sent.init.method };
        ok('  Forget asks the server (POST household/menu-items/forget) and drops it here', forgot && /plugins\/homestead\/household\/menu-items\/forget$/.test(forgot.url)
            && forgot.method === 'POST' && forgot.body.Key === 'menu:#customTabsLink' && !SP._readAllPluginMenuItems()['menu:#customTabsLink']
            && !(SP._readPerAccount(SP.MENU_REPORTED_KEY, me) || {})['menu:#customTabsLink'], JSON.stringify(forgot));
        st.setRespond(() => ({ status: 403, body: 'no' }));
        let refused = false;
        await SP.forgetMenuItem('drawer:.je-nav-bookmarks-item', 'tok').catch(() => { refused = true; });
        ok('  a refusal keeps it', refused && !!SP._readAllPluginMenuItems()['drawer:.je-nav-bookmarks-item']);
        ok('  the buttons are bound when Edit Profile draws the section, with the main account\'s token',
            /this\.fillMenuItemNotes\(content, masterState\.token\);\s*this\.bindMenuItemForget\(content, masterState\.token\);/.test(SRC));
        ok('  a forgotten item that was ticked stays allowed (data-kept)', /if \(toggle && toggle\.checked\) \{[\s\S]{0,200}box\.setAttribute\('data-kept', JSON\.stringify\(kept\)\);/.test(SRC));
        ok('  the row and its button sit together in styles.css', /\.jpf-menu-item \{[^}]*display: flex;/.test(CSS) && /\.jpf-menu-item-forget\.profiles-btn \{/.test(CSS));
    }

    console.log('\n── 1.1.9 (review of 1.1.8): reports back off quietly ─────────────');
    {
        const items = [{ el: fakeEl({}), key: 'drawer:.je-nav-bookmarks-item', name: 'Bookmarks', plugin: 'Jellyfin Enhanced', where: 'drawer' }];
        const reportsOf = e => e.posts.filter(r => /household\/menu-items$/.test(r.url));
        const a = D.loadPlugin(SRC);
        a.PP._pluginMenuElements = () => items;
        a.PP.discoverPluginMenuItems();
        await a.settle();
        ok('a browser tells the server what it sees', reportsOf(a).length === 1);
        // The next page load, the same browser: the same storage.
        const b = D.loadPlugin(SRC);
        b.sandbox.localStorage.setItem(b.PP.MENU_REPORTED_KEY, a.sandbox.localStorage.getItem(a.PP.MENU_REPORTED_KEY));
        b.PP._pluginMenuElements = () => items;
        b.PP.discoverPluginMenuItems();
        ok('  not again on the next page load (kept in localStorage, per account)', reportsOf(b).length === 0);
        b.PP._pluginMenuElements = () => items.concat([{ el: fakeEl({}), key: 'menu:#newThing', name: 'New', plugin: '', where: 'menu' }]);
        b.PP.discoverPluginMenuItems();
        ok('  a new item is told, alone', reportsOf(b).length === 1 && reportsOf(b)[0].body.Items.length === 1 && reportsOf(b)[0].body.Items[0].Key === 'menu:#newThing');
        const me = b.PP.normalizeGuid('main');
        const sent = b.PP._readPerAccount(b.PP.MENU_REPORTED_KEY, me);
        sent['drawer:.je-nav-bookmarks-item'].at = Date.now() - 7 * 3600000;
        b.PP._writePerAccount(b.PP.MENU_REPORTED_KEY, me, sent);
        b.PP.discoverPluginMenuItems();
        ok('  one told 6 hours ago is told again (the server keeps LastSeen to 12 hours)', reportsOf(b).length === 2 && reportsOf(b)[1].body.Items[0].Key === 'drawer:.je-nav-bookmarks-item');

        // 429: quiet, and a 10-minute wait for this account.
        const c = D.loadPlugin(SRC);
        c.PP._pluginMenuElements = () => items;
        c.setRespond(url => (/household\/menu-items$/.test(url) ? { status: 429, body: 'Too many reports.' } : null));
        c.PP.discoverPluginMenuItems();
        await c.settle();
        await new Promise(r => setImmediate(r));
        const cm = c.PP.normalizeGuid('main');
        const wait = Number(c.PP._readPerAccount(c.PP.MENU_REPORT_WAIT_KEY, cm));
        ok('a 429: this account waits about 10 minutes, and what wasn\'t told is told later', wait - Date.now() > 9 * 60000 && wait - Date.now() <= 10 * 60000
            && !(c.PP._readPerAccount(c.PP.MENU_REPORTED_KEY, cm) || {})['drawer:.je-nav-bookmarks-item'], String(wait - Date.now()));
        c.setRespond(() => null);
        c.PP.discoverPluginMenuItems();
        ok('  no report while it waits (no more 429s in the console)', reportsOf(c).length === 1);
        c.PP._writePerAccount(c.PP.MENU_REPORT_WAIT_KEY, cm, Date.now() - 1000);
        c.PP.discoverPluginMenuItems();
        ok('  told again once the wait is over', reportsOf(c).length === 2 && !c.PP._readPerAccount(c.PP.MENU_REPORT_WAIT_KEY, cm));
        ok('  another account on the same browser isn\'t held back', !c.PP._readPerAccount(c.PP.MENU_REPORT_WAIT_KEY, c.PP.normalizeGuid('other')));
        ok('  a longer Retry-After from the server is honoured', /Math\.max\(this\.MENU_REPORT_BACKOFF_MS, isNaN\(after\) \? 0 : after \* 1000\)/.test(SRC)
            && /res\.headers\.get\('Retry-After'\)/.test(SRC));
        ok('  never logged: no console call on the report\'s failure', !/household\/menu-items'\)[\s\S]{0,1600}console\.(warn|error|log)/.test(SRC.slice(SRC.indexOf('_reportMenuItems: function'), SRC.indexOf('mergeHouseholdMenuItems: function'))));
    }

    console.log('\n── the first-use avatar step, clicked as a browser does ─');
    {
        // A browser dispatching a real click (mouse, or Enter on a button) runs a microtask
        // checkpoint after each listener, so a MutationObserver fires between two listeners
        // of the same click. element.click() from script doesn't: these tests dispatch the
        // browser's way, with the real initAvatarPicker.
        const flush = async () => { for (let i = 0; i < 5; i++) await Promise.resolve(); };
        const run = async (how, pickFirst) => {
            const env = D.loadPlugin(SRC);
            const PP = env.PP;
            let observers = [];
            env.sandbox.MutationObserver = function (cb) {
                this.observe = (n) => { observers.push({ n, cb }); };
                this.disconnect = () => { observers = observers.filter(o => o.cb !== cb); };
            };
            const el = (id, classes, attrs) => {
                const cls = new Set(classes || []);
                const listeners = {};
                const a = Object.assign({}, attrs || {});
                const node = {
                    id, _listeners: listeners, style: {}, parentNode: { insertBefore() {} },
                    classList: {
                        add: c => cls.add(c), contains: c => cls.has(c),
                        remove: c => { if (cls.delete(c)) observers.filter(o => o.n === node).forEach(o => Promise.resolve().then(() => o.cb([]))); },
                        toggle: (c, on) => { if (on) cls.add(c); else cls.delete(c); return on; }
                    },
                    addEventListener: (t, fn) => { (listeners[t] = listeners[t] || []).push(fn); },
                    getAttribute: n => (n in a ? a[n] : null), setAttribute: (n, v) => { a[n] = String(v); },
                    focus() {}, remove() {}, contains: () => true, querySelector: () => null, querySelectorAll: () => [],
                    // element.click() from script: every listener, no checkpoint between them.
                    click() { (listeners.click || []).slice().forEach(fn => fn({ preventDefault() {}, stopPropagation() {}, target: node })); }
                };
                return node;
            };
            const sources = el('own-picture-sources', ['picture-dialog-backdrop']);
            const done = el('own-picture-done');
            const change = el('own-change-picture');
            const fox = el('', ['avatar-library-item'], { 'data-id': 'starter-fox', 'data-builtin': '1', 'data-url': '/avatars/fox.png' });
            const host = el('jpf-own-picture');
            host.querySelector = sel => ({ '#own-picture-sources': sources, '#own-picture-done': done, '#own-change-picture': change }[sel] || null);
            host.querySelectorAll = sel => (sel === '.avatar-library-item' ? [fox] : []);
            let keepBtn = null;
            env.sandbox.document.createElement = tag => (tag === 'div' ? host : (keepBtn = el('own-keep-letter')));
            env.sandbox.document.getElementById = () => null;
            env.sandbox.document.body.appendChild = () => {};
            PP.fetchAvatarLibrary = () => Promise.resolve({ allowCustomUploads: false, avatars: [] });
            PP.renderAvatarPicker = () => '';
            PP.applyLook = () => {};
            PP._currentAccount = () => ({ id: 'main', picture: null, color: '#e53935' });
            PP.loadImageFromUrl = () => new Promise(() => {});
            PP._preselectAvatar = () => false;
            const saved = []; let kept = 0;
            PP._saveOwnPicture = c => { saved.push(c); return Promise.resolve(); };
            PP._keepLetter = () => { kept++; return Promise.resolve(); };
            const fire = async (node, type, evt) => {
                for (const fn of (node._listeners[type] || []).slice()) { fn(Object.assign({ preventDefault() {}, stopPropagation() {}, target: node }, evt || {})); await flush(); }
            };
            await PP.showOwnPictureDialog({ firstUse: true, suggested: null });
            await flush();
            if (!sources.classList.contains('is-open')) return { error: 'the picker did not open' };
            if (pickFirst) await fire(fox, 'click');
            if (how === 'done') await fire(done, 'click');
            if (how === 'escape') await fire(sources, 'keydown', { key: 'Escape' });
            if (how === 'backdrop') await fire(sources, 'click', { target: sources });
            if (how === 'keep') await fire(keepBtn, 'click');
            await flush();
            return { saved: saved.map(c => c.libraryId), kept };
        };
        const picked = await run('done', true);
        ok('a pick then Done, clicked as a browser does, saves the pick (me/picture), not Keep my letter',
            JSON.stringify(picked) === JSON.stringify({ saved: ['starter-fox'], kept: 0 }), JSON.stringify(picked));
        const none = await run('done', false);
        ok('  Done with nothing picked keeps the letter', JSON.stringify(none) === JSON.stringify({ saved: [], kept: 1 }), JSON.stringify(none));
        for (const how of ['keep', 'escape', 'backdrop']) {
            const r = await run(how, true);
            ok('  a pick then ' + { keep: 'Keep my letter', escape: 'Escape', backdrop: 'a click outside' }[how] + ' keeps the letter (as the spec says)',
                JSON.stringify(r) === JSON.stringify({ saved: [], kept: 1 }), JSON.stringify(r));
        }
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
