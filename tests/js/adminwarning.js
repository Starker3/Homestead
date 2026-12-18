// the web keeps the main account's sign-in in the browser so
// switching works like the apps. When that main account is a server administrator, its own
// settings say so in one line, and suggest a main account that isn't one for a household
// with children.
//
// Runs the real showEditProfileModal against a stub DOM.
//
//   node tests/js/adminwarning.js [path/to/profiles.js]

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

const KID = { profileUserId: 'kid', profileName: 'Kid', isMaster: false, hasPin: true,
    lockoutMinutes: 20, bypassPinOnLocalNetwork: false, allowedDeviceIds: [], enabledFolders: null,
    blockedTags: [], allowedTags: [], avatarColor: '#1F77B4' };
const MAIN = Object.assign({}, KID, { profileUserId: 'main', profileName: 'Bard', isMaster: true, isHomestead: false });

function setup() {
    const env = D.loadPlugin(SRC);
    const { PP } = env;
    env.setRespond((url) => /^Users\//.test(url)
        ? { status: 200, body: { Policy: { MaxParentalRating: 14, EnableAllFolders: true } } }
        : { status: 200, body: {} });
    PP.beginNavigation = () => 1;
    PP.navIsCurrent = () => true;
    PP.readMasterState = () => ({ masterUserId: 'main', token: 'tok' });
    PP.fetchAndRenderProfiles = () => {};
    PP.showAlert = () => {};
    PP.masterPin = '2468';
    PP.currentProfiles = [MAIN, KID];
    PP.fetchSharedFormData = () => Promise.resolve({
        libraries: [], devices: [], libraryTags: [],
        avatarLibrary: { allowCustomUploads: true, avatars: [] },
        ratings: null
    });
    return env;
}

async function open(profile) {
    const env = setup();
    env.PP.showEditProfileModal(Object.assign({}, profile));
    await env.settle();
    const html = String(env.content.innerHTML || '');
    const el = env.content.querySelector('#edit-admin-main-warning');
    return el ? { el, html } : null;
}

(async () => {
    console.log('\n── The main account\'s own settings ────────────────────────────');
    let warning = await open(Object.assign({}, MAIN, { isAdministrator: true }));
    ok('an administrator main account sees the warning', !!warning);
    const text = warning ? warning.html : '';
    ok('it says the browser keeps the sign-in and suggests a main account that isn\'t an administrator',
        /keeps its sign-in/.test(text) && /isn(&#39;|&#x27;|')t an administrator/.test(text), text);

    warning = await open(Object.assign({}, MAIN, { isAdministrator: false }));
    ok('a main account that isn\'t an administrator sees none', !warning);

    warning = await open(Object.assign({}, KID, { isAdministrator: true }));
    ok('a profile never sees it (a profile is never an administrator anyway)', !warning);

    console.log('');
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
