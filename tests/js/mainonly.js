// Homestead: only the main account can open a profile.
//
// The server answers a profile's token on /switch and /verify-pin with 403 and
// X-Homestead-Refusal: main-account-required. The web switcher drops the main account's
// token after a switch on purpose, so there is nothing to fall back on: the profile's own
// session must be ended and the browser sent to Jellyfin's sign-in page. Before this, the
// refusal would have left the switching spinner up or shown a raw error.
//
// Behavioural, against the shipped profiles.js evaluated in a sandbox (the session.js
// pattern): init() is swapped for an export, fetch is scripted.
'use strict';

const fs = require('fs');
const vm = require('vm');
const L = require('./_lib');

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else {
        fails.push(name + (detail ? '  — ' + detail : ''));
        console.log('  FAIL  ' + name + (detail ? '  — ' + detail : ''));
    }
}

let src = fs.readFileSync(L.profilesPath(), 'utf8');
const INIT = 'ProfilesPlugin.init();';
if (src.split(INIT).length - 1 !== 1) {
    console.error('could not find the single init() call to swap for an export');
    process.exit(1);
}
src = src.replace(INIT, 'globalThis.__PROFILES = ProfilesPlugin;');

function storage() {
    const data = {};
    return {
        data,
        getItem(k) { return Object.prototype.hasOwnProperty.call(data, k) ? data[k] : null; },
        setItem(k, v) { data[k] = String(v); },
        removeItem(k) { delete data[k]; }
    };
}

function headers(map) {
    return { get(k) { return Object.prototype.hasOwnProperty.call(map, k) ? map[k] : null; } };
}

// One page, with a scripted answer for /switch and /verify-pin.
function load(answer) {
    const calls = [];
    const state = { reloaded: 0, cleared: 0, hash: '' };
    const sandbox = {
        console: { log() {}, warn() {}, error() {} },
        localStorage: storage(),
        sessionStorage: storage(),
        navigator: { userAgent: 'Mozilla/5.0' },
        setTimeout() {}, clearTimeout() {}, setInterval() {}, clearInterval() {},
        fetch(url, init) {
            calls.push({ url: String(url), init: init || {} });
            if (/homestead\/(switch|verify-pin)$/.test(String(url))) return Promise.resolve(answer());
            return Promise.resolve({ ok: true, status: 204, headers: headers({}), text: () => Promise.resolve('') });
        },
        ApiClient: {
            getUrl(p) { return 'http://server/' + p; },
            getCurrentUserId() { return 'kids'; },
            accessToken() { return 'profile-token'; },
            appName() { return 'Jellyfin Web'; }, deviceName() { return 'Chrome'; },
            deviceId() { return 'dev1'; }, appVersion() { return '10'; },
            clearUser() { state.cleared++; }
        },
        document: {
            addEventListener() {}, removeEventListener() {}, querySelector() { return null; },
            querySelectorAll() { return []; }, getElementById() { return null; },
            createElement() { return { style: {}, classList: { add() {}, remove() {} }, appendChild() {} }; },
            head: { appendChild() {} }, body: { classList: { add() {}, remove() {} } },
            documentElement: { style: { cssText: '', removeProperty() {} }, classList: { add() {}, remove() {} } }
        },
        JSON, Date, Math, Object, Array, String, Number, Boolean, RegExp, Error, Promise
    };
    sandbox.location = {
        reload() { state.reloaded++; },
        get hash() { return state.hash; },
        set hash(v) { state.hash = v; }
    };
    sandbox.window = sandbox;
    sandbox.globalThis = sandbox;
    vm.createContext(sandbox);
    new vm.Script(src, { filename: 'profiles.js' }).runInContext(sandbox);
    const plugin = sandbox.__PROFILES;
    plugin.readMasterState = () => ({ token: 'profile-token', masterUserId: 'main' });
    return { plugin, calls, state };
}

const settle = () => new Promise(r => setImmediate(r));

const refused = () => ({
    ok: false, status: 403,
    headers: headers({ 'X-Homestead-Refusal': 'main-account-required' }),
    text: () => Promise.resolve('Only the main account can open profiles. Sign in to the main account with its password.'),
    json: () => Promise.reject(new Error('not json'))
});

(async function () {
    console.log('\n── A profile token refused by /switch goes to the sign-in page ──');
    {
        const page = load(refused);
        let errored = null;
        page.plugin.executeProfileSwitch('sibling', '1234', msg => { errored = msg; });
        await settle(); await settle(); await settle();
        ok('the browser is sent to Jellyfin\'s sign-in page', page.state.hash === '#/login', page.state.hash);
        ok('and the page reloads there', page.state.reloaded === 1);
        ok('the stored credentials are cleared', page.state.cleared === 1);
        const logout = page.calls.find(c => /Sessions\/Logout$/.test(c.url));
        ok('the profile\'s own session is ended on the server', !!logout
            && /Token="profile-token"/.test(logout.init.headers.Authorization || ''));
        ok('the switch lock is released (no endless spinner)', page.plugin._switchLock === false);
        ok('no error dialog is shown on top of it', errored === null, String(errored));
    }

    console.log('\n── Other refusals keep their old handling ─────────────────────');
    {
        const page = load(() => ({
            ok: false, status: 403, headers: headers({}),
            text: () => Promise.resolve('This server does not let profiles choose a theme.')
        }));
        let errored = null;
        page.plugin.executeProfileSwitch('kids', '1234', msg => { errored = msg; });
        await settle(); await settle(); await settle();
        ok('a 403 without the header does not sign anyone out', page.state.hash === '' && page.state.reloaded === 0);
        ok('it is shown as an error instead', errored === 'This server does not let profiles choose a theme.', String(errored));
    }
    {
        const page = load(() => ({
            ok: false, status: 400, headers: headers({}), text: () => Promise.resolve('Invalid PIN code.')
        }));
        let errored = null;
        page.plugin.executeProfileSwitch('kids', '0000', msg => { errored = msg; });
        await settle(); await settle(); await settle();
        ok('a wrong PIN is still just a wrong PIN', errored === 'Invalid PIN code.' && page.state.reloaded === 0);
    }

    console.log('\n── The PIN checks route the refusal the same way ───────────────');
    {
        const plugin = load(refused).plugin;
        ok('the detector exists', typeof plugin._isMainAccountRequired === 'function');
        ok('it recognises the refusal', plugin._isMainAccountRequired(refused()) === true);
        ok('and nothing else', plugin._isMainAccountRequired({ status: 403, headers: headers({}) }) === false
            && plugin._isMainAccountRequired({ status: 401, headers: headers({ 'X-Homestead-Refusal': 'main-account-required' }) }) === false);
        const raw = fs.readFileSync(L.profilesPath(), 'utf8');
        const uses = (raw.match(/this\._isMainAccountRequired\(res\)/g) || []).length;
        ok('every /switch and /verify-pin response is checked (' + uses + ' places)', uses >= 3);
    }

    console.log('\n── The picker on a profile session: itself, or the main account ──');
    {
        function picker(rows, asMainAccount) {
            const page = load(refused);
            const plugin = page.plugin;
            // The main account signed in (1.1.0: Manage Profiles is drawn only for the main
            // account, or a Full profile with the main account's session kept).
            if (asMainAccount) plugin.isSignedInAsMaster = () => true;
            plugin.beginNavigation = function () {};
            plugin.attachOverlayInteractions = function () {};
            plugin.fitGateToScreen = function () {};
            const overlay = { innerHTML: '' };
            plugin.renderOverlayContent(overlay, plugin.normalizeProfiles ? plugin.normalizeProfiles(rows) : rows);
            return overlay.innerHTML;
        }
        const base = { AvatarColor: '#00A4DC', MasterUserId: 'main', IsHomestead: false };
        const asProfile = [
            Object.assign({}, base, { ProfileUserId: 'main', ProfileName: 'Bard', IsMaster: true, CanOpen: false }),
            Object.assign({}, base, { ProfileUserId: 'kids', ProfileName: 'Kids', IsMaster: false, CanOpen: true, RequiresPin: true }),
            Object.assign({}, base, { ProfileUserId: 'teen', ProfileName: 'Teen', IsMaster: false, CanOpen: false })
        ];
        const html = picker(asProfile);
        const tiles = (html.match(/data-id="([^"]+)"/g) || []).map(m => m.slice(9, -1));
        ok('a profile session shows only its own tile', tiles.length === 1 && tiles[0] === 'kids', tiles.join(','));
        ok('and offers "Sign in to the main account"', /id="profiles-main-signin-btn"/.test(html) && /Sign in to the main account/.test(html));
        ok('and no Manage Profiles or Settings', !/profiles-toggle-manage-btn/.test(html) && !/profiles-settings-btn/.test(html));

        const asMain = asProfile.map(r => Object.assign({}, r, { CanOpen: true }));
        const mainHtml = picker(asMain, true);
        const mainTiles = (mainHtml.match(/data-id="([^"]+)"/g) || []).length;
        ok('the main account still sees every tile and Manage Profiles',
            mainTiles === 3 && /profiles-toggle-manage-btn/.test(mainHtml) && !/profiles-main-signin-btn/.test(mainHtml), String(mainTiles));
    }

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})();
