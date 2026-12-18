// The PIN pads unlock at the 4th digit (owner, 7 Dec; Homestead 1.1.0).
//
// Every PIN set since Homestead 1.0.0 is four digits, and the Starkfin apps open a
// profile as the 4th digit goes in. Both Homestead pads, a profile's and the main
// account's, now do the same:
//   - the 4th digit, typed or tapped on the round keys, sends what Unlock sends, at once;
//   - while that is being checked, nothing more is taken (typing or keys);
//   - a wrong PIN clears the dots and shows the error, and the pad takes digits again;
//   - Unlock still works, and an older, longer PIN filled in at once still goes through it.
//
// Runs the real promptPinEntry and promptMasterPinEntry against a stub DOM and a stub
// server. No real PIN is typed anywhere.
//
//   node tests/js/pinauto.js [path/to/profiles.js]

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

function setup() {
    const env = D.loadPlugin(SRC);
    const { PP } = env;
    env.sandbox.setTimeout = () => 0;      // the pause check never fires by itself here
    env.sandbox.clearTimeout = () => {};
    PP.beginNavigation = () => 1;
    PP.navIsCurrent = () => true;
    PP.readMasterState = () => ({ masterUserId: 'main', token: 'tok' });
    PP.showAlert = () => {};
    PP.showProfileOverlay = () => {};
    PP.handleSessionExpired = () => {};
    PP.currentProfiles = [
        { profileUserId: 'main', profileName: 'Alex', isMaster: true, isHomestead: false, hasPin: true },
        { profileUserId: 'kid', profileName: 'Ruby', isMaster: false, isHomestead: false, hasPin: true }
    ];
    // The profile pad's Unlock path: one call per submit, answered later by the harness.
    env.switches = [];
    PP.executeProfileSwitch = (id, pin, onError) => { env.switches.push({ pin, onError }); };
    env.verifies = () => env.posts.filter(p => p.url === 'plugins/homestead/verify-pin');
    return env;
}

function wire(env, id) {
    const input = env.content.querySelector('#' + id);
    // The keys fire the input's own 'input' event; the stub node runs its listeners.
    input.dispatchEvent = (e) => input.fire(e.type);
    return input;
}

// A key typed into the box: refused while the box is read-only, as a browser does.
async function type(env, input, digits) {
    for (const d of digits) {
        if (input.readOnly) continue;
        input.value += d;
        input.fire('input');
        await env.settle();
    }
}

const key = (env, digit) => env.content.querySelectorAll('.pin-key').find(k => k.getAttribute('data-digit') === String(digit));

(async () => {
    console.log('\n── The profile PIN pad ─────────────────────────────────────────');
    {
        const env = setup();
        env.PP.promptPinEntry('kid');
        const input = wire(env, 'profile-pin-input');
        await type(env, input, '123');
        ok('three digits send nothing', env.switches.length === 0 && env.verifies().length === 0);
        await type(env, input, '4');
        ok('the 4th digit sends at once, as Unlock does (' + env.switches.length + ')',
            env.switches.length === 1 && env.switches[0].pin === '1234');
        ok('and nothing silent beside it', env.verifies().length === 0);
        ok('while it is checked the box takes nothing more', input.readOnly === true);
        await type(env, input, '9');
        key(env, 5).click();
        await env.settle();
        ok('typing and the keys are both ignored meanwhile', input.value === '1234' && env.switches.length === 1, input.value);
        env.content.querySelector('#pin-submit-btn').click();
        await env.settle();
        ok('and Unlock does not send it twice', env.switches.length === 1);

        // The server says no.
        env.switches[0].onError('Incorrect PIN. Please try again.');
        await env.settle();
        const err = env.content.querySelector('#pin-error-msg');
        ok('a wrong PIN clears the dots', input.value === '');
        ok('shows the error', err.style.display === 'block' && /Incorrect/.test(err.textContent), err.textContent);
        ok('and the pad takes digits again', input.readOnly === false);

        // Tapped on the round keys this time.
        for (const d of [9, 8, 7]) { key(env, d).click(); await env.settle(); }
        ok('three taps send nothing', env.switches.length === 1);
        key(env, 6).click();
        await env.settle();
        ok('the 4th tap sends', env.switches.length === 2 && env.switches[1].pin === '9876', env.switches.map(s => s.pin).join(','));
    }

    console.log('\n── Unlock, and an older, longer PIN ───────────────────────────');
    {
        const env = setup();
        env.PP.promptPinEntry('kid');
        const input = wire(env, 'profile-pin-input');
        input.value = '123456';   // filled in at once: a paste, a password manager
        input.fire('input');
        await env.settle();
        ok('six digits at once do not send by themselves', env.switches.length === 0);
        env.content.querySelector('#pin-submit-btn').click();
        await env.settle();
        ok('Unlock sends them', env.switches.length === 1 && env.switches[0].pin === '123456');
        ok('Unlock is still a button anyone can reach',
            /<button id="\$\{o\.submitId\}" class="profiles-btn btn-primary">/.test(SRC));
    }

    console.log('\n── The main account\'s PIN pad ──────────────────────────────────');
    {
        const env = setup();
        let answer = null;
        env.setRespond(() => answer);
        let opened = 0;
        env.PP.promptMasterPinEntry('manage', () => { opened++; });
        const input = wire(env, 'master-pin-input');

        answer = { status: 400, body: 'Incorrect Master PIN. Please try again.' };
        await type(env, input, '1111');
        ok('the 4th digit sends one verify-pin, with the PIN (' + env.verifies().length + ')',
            env.verifies().length === 1 && env.verifies()[0].body.pin === '1111');
        const err = env.content.querySelector('#master-pin-error-msg');
        ok('a wrong PIN clears the dots and shows the error',
            input.value === '' && err.style.display === 'block' && /Incorrect/.test(err.textContent), err.textContent);
        ok('and the pad takes digits again', input.readOnly === false);
        ok('nothing opened', opened === 0);

        answer = { status: 200, body: {} };
        await type(env, input, '2222');
        ok('the right PIN opens at the 4th digit', opened === 1 && env.verifies().length === 2);
    }
    {
        // Held while the answer is on its way.
        const env = setup();
        let release;
        env.sandbox.fetch = (url, init) => {
            env.posts.push({ url: String(url), body: JSON.parse(init.body), init });
            return new Promise(r => { release = () => r({ ok: false, status: 400, text: () => Promise.resolve('Incorrect Master PIN.') }); });
        };
        env.PP.promptMasterPinEntry('manage', () => {});
        const input = wire(env, 'master-pin-input');
        await type(env, input, '3333');
        await type(env, input, '4');
        key(env, 7).click();
        await env.settle();
        ok('while the main PIN is checked, nothing more is taken', input.value === '3333' && env.verifies().length === 1, input.value);
        release();
        await env.settle();
        ok('until the answer comes back', input.readOnly === false && input.value === '');
    }

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    process.exit(fails.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
