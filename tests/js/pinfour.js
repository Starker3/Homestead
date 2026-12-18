// Homestead: every new PIN is exactly four digits (owner decision, 15 Nov).
//
// The create and edit forms take four digits at most and refuse anything else with
// "A PIN must be 4 digits." before sending. The boxes where an existing PIN is typed
// (a profile's PIN, the main account's PIN) keep room for eight, so a PIN saved before
// this build, of another length, can still be typed until it is changed.
//
// Runs the real showAddProfileModal and showEditProfileModal against a stub DOM.
//
//   node tests/js/pinfour.js [path/to/profiles.js]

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

const KID = { profileUserId: 'kid', profileName: 'Kid', isMaster: false, hasPin: true,
    lockoutMinutes: 20, bypassPinOnLocalNetwork: false, allowedDeviceIds: [], enabledFolders: null,
    blockedTags: [], allowedTags: [], avatarColor: '#1F77B4', theme: null };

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
    PP._themeSettings = { theme: 'homestead', defaultTheme: 'homestead', allow: true };
    PP.currentProfiles = [
        { profileUserId: 'main', profileName: 'Bard', isMaster: true, isHomestead: false, hasPin: true },
        KID
    ];
    PP.fetchSharedFormData = () => Promise.resolve({
        libraries: [{ Id: '11111111-1111-1111-1111-111111111111', Name: 'Movies' }],
        devices: [], libraryTags: [],
        avatarLibrary: { allowCustomUploads: true, avatars: [] },
        ratings: null
    });
    return env;
}

async function create(pin) {
    const env = setup();
    env.PP.showAddProfileModal();
    await env.settle();
    const c = env.content;
    const input = c.querySelector('#create-pin-input');
    c.querySelector('#create-name-input').value = 'Newkid';
    // the type, the libraries and the age limit are chosen, not preset.
    c.querySelectorAll('.profile-type-option').filter(r => r.getAttribute('data-prefix') === 'create')[0].click();
    c.querySelectorAll('.library-choice-option')[0].click();
    c.querySelector('#create-rating-select').value = '';
    input.value = pin;
    env.posts.length = 0;
    const btn = c.querySelector('#create-submit-btn');
    if (btn) btn.click();
    await env.settle();
    const sent = env.posts.filter(p => p.url === 'plugins/homestead/create')[0];
    const err = c.querySelector('#create-error-msg');
    return { input, sent, error: err ? err.textContent : '' };
}

async function edit(pin) {
    const env = setup();
    env.PP.showEditProfileModal(Object.assign({}, KID));
    await env.settle();
    const c = env.content;
    const input = c.querySelector('#edit-pin-input');
    input.value = pin;
    input.fire('input');
    env.posts.length = 0;
    const btn = c.querySelector('#edit-submit-btn');
    if (btn) btn.click();
    await env.settle();
    const sent = env.posts.filter(p => p.url === 'plugins/homestead/update')[0];
    const err = c.querySelector('#edit-pin-error');
    return { input, sent, error: err ? err.textContent : '' };
}

(async () => {
    console.log('\n── Creating a profile ──────────────────────────────────────────');
    let r = await create('1234');
    ok('the PIN box takes four characters (maxlength="4")', r.input && r.input.getAttribute('maxlength') === '4',
       r.input && r.input.getAttribute('maxlength'));
    ok('a four-digit PIN is sent', !!r.sent && r.sent.body.pin === '1234', r.sent ? JSON.stringify(r.sent.body.pin) : 'no post');
    for (const bad of ['123', '12345', '123456', '12345678', '12a4']) {
        r = await create(bad);
        ok('"' + bad + '" is refused before sending', !r.sent, r.sent ? JSON.stringify(r.sent.body.pin) : '');
        ok('"' + bad + '" says "A PIN must be 4 digits."', r.error === 'A PIN must be 4 digits.', r.error);
    }
    r = await create('');
    ok('no PIN still creates an unprotected profile', !!r.sent && !r.sent.body.pin, r.sent ? JSON.stringify(r.sent.body.pin) : 'no post');

    console.log('\n── Editing a profile ───────────────────────────────────────────');
    r = await edit('9753');
    ok('the PIN box takes four characters (maxlength="4")', r.input && r.input.getAttribute('maxlength') === '4',
       r.input && r.input.getAttribute('maxlength'));
    ok('a four-digit PIN is sent', !!r.sent && r.sent.body.pin === '9753', r.sent ? JSON.stringify(r.sent.body.pin) : 'no post');
    for (const bad of ['123', '12345', '123456']) {
        r = await edit(bad);
        ok('"' + bad + '" is refused before sending', !r.sent, r.sent ? JSON.stringify(r.sent.body.pin) : '');
        ok('"' + bad + '" says it must be 4 digits, and how many were typed',
           r.error === 'A PIN must be 4 digits — you entered ' + bad.length + '.', r.error);
    }
    r = await edit('12a4');
    ok('"12a4" is refused as not digits', !r.sent && /digits/i.test(r.error), r.error);

    console.log('\n── Typing an existing PIN ──────────────────────────────────────');
    // An older PIN of five to eight digits still opens its profile (the server accepts
    // whatever is stored), so the boxes it is typed into must still hold eight.
    // 1.1.0: both PIN screens draw their input from one template (_pinPadHtml).
    const padInput = /<input type="text" id="\$\{o\.inputId\}"[^>]*>/.exec(SRC);
    ok('the PIN pad\'s input still holds eight digits', !!padInput && /maxlength="8"/.test(padInput[0]),
        padInput && padInput[0].slice(0, 80));
    for (const id of ['profile-pin-input', 'master-pin-input']) {
        const m = new RegExp("inputId: '" + id + "'").exec(SRC);
        ok('#' + id + ' is that input', !!m);
    }

    console.log('\n── Every language says four ────────────────────────────────────');
    const en = /'profileForm\.pinLengthCreate': '([^']*)'/.exec(SRC);
    ok('English: "A PIN must be 4 digits."', !!en && en[1] === 'A PIN must be 4 digits.', en && en[1]);
    for (const f of fs.readdirSync(L.i18nDir()).filter(n => n.endsWith('.json'))) {
        const cat = JSON.parse(fs.readFileSync(path.join(L.i18nDir(), f), 'utf8'));
        for (const key of ['profileForm.pinLengthCreate', 'profileForm.pinLengthEdit']) {
            if (!(key in cat)) continue;
            ok(f + ' ' + key + ' says 4 and not 8', /4/.test(cat[key]) && !/8/.test(cat[key]), cat[key]);
        }
    }

    console.log();
    if (fails.length) {
        fails.forEach(f => console.log('   - ' + f));
        console.log(pass + ' passed, ' + fails.length + ' failed');
        process.exit(1);
    }
    console.log(pass + ' passed, 0 failed');
})().catch(e => { console.error(e); process.exit(1); });
