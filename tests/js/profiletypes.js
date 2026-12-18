// Profile types and Quick Connect in the web UI (owner, 7 Dec; Homestead 1.1.0).
//
//   - the create and edit forms offer Full or Restricted, in the apps' words, starting on
//     Restricted; a household's main account gets no choice; the choice is sent as
//     profileType;
//   - the list's profileType reaches the client (an older server's nothing is Restricted);
//   - Jellyfin's Quick Connect page: a Full profile or the main account approves through
//     Homestead's dialog (the code, then the household PIN on the round pad, sent at the
//     4th digit to plugins/homestead/quickconnect/authorize); a Restricted profile gets the
//     reason instead of the form;
//   - a Restricted profile sees in Jellyfin's settings what the apps show it.
//
//   node tests/js/profiletypes.js [path/to/profiles.js]
'use strict';
const L = require('./_lib');
const D = require('./_stubdom');
const SRC = L.readProfiles();
const CSS = L.extractCss();

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}

const MAIN = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
const KIDS = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
const TEEN = 'cccccccccccccccccccccccccccccccc';
const CACHED = JSON.stringify([
    { profileUserId: MAIN, isMaster: true, hasPin: true, profileName: 'Alex' },
    { profileUserId: KIDS, isMaster: false, profileType: 'Full', profileName: 'Ruby' },
    { profileUserId: TEEN, isMaster: false, profileType: 'Restricted', profileName: 'Sam' }
]);

function setup(user) {
    const env = D.loadPlugin(SRC);
    env.sandbox.ApiClient.getCurrentUserId = () => user;
    env.sandbox.ApiClient.accessToken = () => 'tok-' + user;
    env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', CACHED);
    env.sandbox.localStorage.setItem(env.PP.config.masterStorageKey, JSON.stringify({ masterUserId: MAIN }));
    return env;
}

(async () => {
    console.log('\n── The forms: Full or Restricted ──────────────────────────────');
    {
        const env = setup(MAIN);
        // the create form chooses neither (Create asks for one); a
        // profile with no type is Full.
        ok('the create form chooses no type for a new profile', /this\.renderProfileTypePicker\('create', null\)/.test(SRC)
            && !/aria-checked="true"/.test(env.PP.renderProfileTypePicker('create', null)));
        ok('a profile with no type shows as Full (ruling 7 Dec: only an explicit Restricted restricts)',
            /data-type="Full"[^>]*role="radio"\s*aria-checked="true"/.test(env.PP.renderProfileTypePicker('edit', undefined).replace(/\s+/g, ' ')));
        const html = env.PP.renderProfileTypePicker('create', 'Restricted');
        ok('two choices, Restricted first and chosen', /data-type="Restricted"[^>]*role="radio"\s*aria-checked="true"/.test(html.replace(/\s+/g, ' '))
            && html.indexOf('data-type="Restricted"') < html.indexOf('data-type="Full"'), html.slice(0, 200));
        ok('in the apps\' words', html.includes('Can change settings and manage other profiles.')
            && html.includes('Can only change their own subtitles, audio and avatar in Settings.'));
        const content = D.makeContent();
        content.innerHTML = '<div>' + html + '</div>';
        const read = env.PP.bindProfileTypePicker(content, 'create');
        ok('it reads Restricted untouched', read() === 'Restricted');
        content.querySelectorAll('.profile-type-option').find(n => n.getAttribute('data-type') === 'Full').click();
        ok('and Full once Full is chosen', read() === 'Full');
        ok('the create form sends it', /const profileType = this\.readProfileType\(content, 'create'\)/.test(SRC)
            && /profileType: profileType\b/.test(SRC));
        ok('the edit form sends it', /profileType: this\.readProfileType\(content, 'edit'\)/.test(SRC));
        ok('read when saved', env.PP.readProfileType(content, 'create') === 'Full');
        ok('and offers it only for a profile, not the main account', /\$\{isSub \? this\.renderProfileTypePicker\('edit', profile\.profileType \|\| 'Full'\) : ''\}/.test(SRC));
        const norm = env.PP.normalizeProfiles([{ ProfileUserId: KIDS, ProfileType: 'Full' }, { ProfileUserId: TEEN }]);
        ok('the list\'s type reaches the client; nothing (no type, or an older server) is Full',
            norm[0].profileType === 'Full' && norm[1].profileType === 'Full');
        const norm2 = env.PP.normalizeProfiles([{ ProfileUserId: KIDS, ProfileType: 'Restricted' }]);
        ok('only an explicit Restricted is Restricted', norm2[0].profileType === 'Restricted');
    }

    console.log('\n── Who is what ─────────────────────────────────────────────────');
    ok('the main account', setup(MAIN).PP.householdRole() === 'main');
    ok('a Full profile', setup(KIDS).PP.householdRole() === 'full');
    ok('a Restricted profile', setup(TEEN).PP.householdRole() === 'restricted');

    console.log('\n── Quick Connect through Homestead ────────────────────────────');
    {
        const env = setup(KIDS);
        let dialog = null;
        env.sandbox.document.createElement = () => {
            const c = D.makeContent();
            c.remove = () => { c.removed = true; };
            dialog = dialog || c;
            return c;
        };
        env.sandbox.document.body = { appendChild: () => {} };
        env.sandbox.document.getElementById = () => null;
        let alerted = null;
        env.PP.showAlert = (title, body) => { alerted = body; };
        let answer = { status: 400, body: 'Invalid Master PIN code.' };
        env.setRespond(() => answer);
        env.PP.showQuickConnectDialog('');
        const code = dialog.querySelector('#profiles-qc-code');
        ok('first the code', !!code);
        code.value = '123456';
        dialog.querySelector('#profiles-qc-next').click();
        const pin = dialog.querySelector('#profiles-qc-pin');
        ok('then the household PIN on the round pad', !!pin && dialog.querySelectorAll('.pin-key').filter(k => /^[0-9]$/.test(k.getAttribute('data-digit') || '')).length === 10);
        pin.dispatchEvent = (e) => pin.fire(e.type);
        for (const d of '987') { pin.value += d; pin.fire('input'); await env.settle(); }
        ok('three digits send nothing', env.posts.length === 0);
        pin.value += '6'; pin.fire('input'); await env.settle();
        const sent = env.posts.filter(p => /quickconnect\/authorize/.test(p.url));
        ok('the 4th digit sends the code and the household PIN to Homestead',
            sent.length === 1 && sent[0].body.Code === '123456' && sent[0].body.HouseholdPin === '9876', JSON.stringify(sent.map(s => s.body)));
        const err = dialog.querySelector('#profiles-qc-pin-error');
        ok('a wrong PIN clears the dots and says so, as the household PIN (1.1.3)', pin.value === '' && err.style.display === 'block' && /Incorrect household PIN/.test(err.textContent), err.textContent);
        answer = { status: 204, body: '' };
        for (const d of '1111') { pin.value += d; pin.fire('input'); await env.settle(); }
        ok('the right one: approved, closed, and said', alerted === 'Approved. The other device is signing in.' && dialog.removed === true);
        ok('never Jellyfin\'s own /QuickConnect/Authorize', !env.posts.some(p => /QuickConnect\/Authorize/i.test(p.url) && !/homestead/.test(p.url)));
    }
    {
        ok('Jellyfin\'s Quick Connect form is taken over for the main account and Full profiles',
            /form\.addEventListener\('submit', \(e\) => \{\s*e\.preventDefault\(\);\s*e\.stopImmediatePropagation\(\);\s*this\.showQuickConnectDialog/.test(SRC));
        ok('a Restricted profile gets the reason in its place', /if \(role === 'restricted'\) \{[\s\S]{0,300}t\('quickConnect\.restricted'\)[\s\S]{0,200}form\.style\.display = 'none'/.test(SRC));
        ok('the main account with no household PIN is taken over too (it sets one first)', !/if \(role === 'main' && !this\._householdHasPin\(\)\) return;/.test(SRC));
    }

    console.log('\n── Manage Profiles and Add profile from a profile (owner, 7 Dec) ─');
    {
        const kept = JSON.stringify({ serverId: '', userId: MAIN, token: 'tok-main' });
        const asFull = setup(KIDS);
        asFull.sandbox.localStorage.setItem(asFull.PP.config.mainTokenKey, kept);
        ok('a Full profile, with the main account\'s session kept, is offered them', asFull.PP.canActAsMain() === true);
        const asRestricted = setup(TEEN);
        asRestricted.sandbox.localStorage.setItem(asRestricted.PP.config.mainTokenKey, kept);
        ok('a Restricted profile is not', asRestricted.PP.canActAsMain() === false);
        ok('the main account always is', setup(MAIN).PP.canActAsMain() === true);
        ok('and the gate draws Manage Profiles only then', /this\.canActAsMain\(\) \|\| this\.isManageMode\s*\?\s*`<button id="profiles-toggle-manage-btn"/.test(SRC));
    }

    console.log('\n── Quick Connect with no household PIN (owner, 7 Dec) ─────────');
    {
        const env = setup(MAIN);
        env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([
            { profileUserId: MAIN, isMaster: true, hasPin: false, profileName: 'Alex', avatarColor: '#5A54D6' }
        ]));
        let dialog = null;
        env.sandbox.document.createElement = () => { const c = D.makeContent(); c.remove = () => { c.removed = true; }; dialog = dialog || c; return c; };
        env.sandbox.document.body = { appendChild: () => {} };
        env.sandbox.document.getElementById = () => null;
        env.setRespond(() => ({ status: 200, body: {} }));
        env.PP.showQuickConnectDialog('');
        const typeIn = async (id, digits) => {
            const box = dialog.querySelector('#' + id);
            box.dispatchEvent = (e) => box.fire(e.type);
            for (const d of digits) { box.value += d; box.fire('input'); await env.settle(); }
        };
        ok('the main account is asked to set a household PIN first', !!dialog.querySelector('#profiles-qc-newpin') && dialog.innerHTML.includes('Set a household PIN first'));
        await typeIn('profiles-qc-newpin', '2468');
        ok('then to enter it again', dialog.innerHTML.includes('Enter the same PIN again') && env.posts.length === 0);
        await typeIn('profiles-qc-newpin', '1357');
        ok('two that differ: asked again from the start, nothing sent', dialog.innerHTML.includes("The PINs didn't match") && env.posts.length === 0);
        await typeIn('profiles-qc-newpin', '2468');
        await typeIn('profiles-qc-newpin', '2468');
        const set = env.posts.filter(p => /homestead\/update/.test(p.url));
        ok('the same twice: set with the main account\'s own /update, its colour kept',
            set.length === 1 && set[0].body.pin === '2468' && set[0].body.profileId === MAIN && set[0].body.avatarColor === '#5A54D6', JSON.stringify(set.map(x => x.body)));
        ok('then on to the code', !!dialog.querySelector('#profiles-qc-code'));
        ok('and the household now counts as having a PIN', env.PP._householdHasPin() === true);
        ok('a Full profile is not asked (the server says 409 "Set one first")', /if \(this\.householdRole\(\) === 'main' && !this\._householdHasPin\(\)\) setPinFirst\(start\);/.test(SRC));
    }

    console.log('\n── What a Restricted profile sees in Jellyfin\'s settings ─────');
    // 1.1.1: an allowlist. Every item but Subtitles, Playback and Homestead's
    // own is hidden, whoever added it (tests/js/restrictedmenu.js drives it).
    ok('only Subtitles, Playback and Homestead\'s own items (an allowlist)',
        /html\.jpf-household-restricted #myPreferencesMenuPage \.listItem-border:not\(\.lnkSubtitlePreferences\):not\(\.lnkPlaybackPreferences\):not\(\.jpf-keep\)/.test(CSS));
    // Ruling, 7 Dec: no Sign out for a Restricted profile, as in the apps. Switch profile is
    // the way out; Sign out would leave the household at Jellyfin's sign-in page.
    ok('and no Sign out, wherever Jellyfin draws one', /html\.jpf-household-restricted \.btnLogout[,\s]/.test(CSS));
    ok('nor Jellyfin Enhanced\'s section of the navigation drawer', /html\.jpf-household-restricted \.jellyfinEnhancedSection:not\(\.jpf-has-allowed\),/.test(CSS));
    ok('nor is Sign out on the script\'s list of items to keep', !/const allowed = '[^']*btnLogout/.test(SRC));
    ok('and not the password section (any household profile)', /html\.jpf-household-profile \.updatePasswordForm/.test(CSS));

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    process.exit(fails.length ? 1 : 0);
})().catch(e => { console.error(e); process.exit(1); });
