// the new-profile form asks for a choice instead of pre-choosing one.
//
// The owner, 12 Dec, after real users tried the form: on Create Profile the age limit, the
// profile type and the libraries are required and nothing is pre-selected. The libraries
// are two choices, "All libraries" and "Selected libraries"; the list only shows under
// Selected, which needs at least one library ticked. Create stays enabled: pressed with
// something missing it says what, in one sentence, and focus moves to the first missing
// field. A choice with only one allowed option shows it as already chosen. Edit Profile
// keeps showing the profile's saved values.
//
// Runs the real showAddProfileModal and showEditProfileModal against a stub DOM.
//
//   node tests/js/createrequired.js [path/to/profiles.js]

'use strict';
const L = require('./_lib');
const D = require('./_stubdom');

const SRC = L.readProfiles();

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail !== undefined ? ' — ' + detail : '')); }
}

const MOVIES = '11111111-1111-1111-1111-111111111111';
const SHOWS = '22222222-2222-2222-2222-222222222222';
const KID = { profileUserId: 'kid', profileName: 'Kid', isMaster: false, hasPin: false, profileType: 'Full',
    lockoutMinutes: 20, bypassPinOnLocalNetwork: false, allowedDeviceIds: [], enabledFolders: null, allLibraries: true,
    blockedTags: [], allowedTags: [], avatarColor: '#1F77B4', theme: null };

/// `mainLimit`: the main account's own MaxParentalRating (null for none).
function setup(opts) {
    opts = opts || {};
    const env = D.loadPlugin(SRC);
    const { PP } = env;
    const mainLimit = opts.mainLimit === undefined ? null : opts.mainLimit;
    env.setRespond((url) => {
        if (url === 'Users/main') return { status: 200, body: { Policy: { MaxParentalRating: mainLimit, EnableAllFolders: true } } };
        if (url === 'Users/kid') return { status: 200, body: { Policy: { MaxParentalRating: 10, EnableAllFolders: true } } };
        return { status: 200, body: {} };
    });
    PP.beginNavigation = () => 1;
    PP.navIsCurrent = () => true;
    PP.readMasterState = () => ({ masterUserId: 'main', token: 'tok' });
    PP.fetchAndRenderProfiles = () => {};
    PP.showAlert = () => {};
    PP.masterPin = '2468';
    PP._themeSettings = { theme: 'homestead', defaultTheme: 'homestead', allow: true };
    PP.currentProfiles = [{ profileUserId: 'main', profileName: 'Bard', isMaster: true, isHomestead: false, hasPin: true }, KID];
    PP.fetchSharedFormData = () => Promise.resolve({
        libraries: opts.libraries || [{ Id: MOVIES, Name: 'Movies' }, { Id: SHOWS, Name: 'Shows' }],
        devices: [], libraryTags: [],
        avatarLibrary: { allowCustomUploads: true, avatars: [] },
        ratings: null
    });
    return env;
}

/// Opens Create Profile with a name typed in, and records which node was focused last.
async function openCreate(opts) {
    const env = setup(opts);
    env.PP.showAddProfileModal();
    await env.settle();
    const c = env.content;
    const name = c.querySelector('#create-name-input');
    if (name) name.value = 'Newkid';
    env.focused = null;
    const watch = (node, label) => { if (node) node.focus = () => { env.focused = label; }; };
    typeRows(c).forEach(r => watch(r, 'type:' + r.getAttribute('data-type')));
    libRows(c).forEach(r => watch(r, 'libraries:' + r.getAttribute('data-choice')));
    c.querySelectorAll('.library-checkbox').forEach(cb => watch(cb, 'library:' + cb.value));
    watch(c.querySelector('#create-rating-select'), 'rating');
    env.create = async () => {
        env.posts.length = 0;
        const err = c.querySelector('#create-error-msg');
        if (err) err.textContent = '';
        c.querySelector('#create-submit-btn').click();
        await env.settle();
        return {
            sent: env.posts.filter(p => p.url === 'plugins/homestead/create')[0],
            error: err ? err.textContent : '',
            focused: env.focused
        };
    };
    return env;
}

const typeRows = c => c.querySelectorAll('.profile-type-option').filter(r => r.getAttribute('data-prefix') === 'create');
const libRows = c => c.querySelectorAll('.library-choice-option');
const checked = rows => rows.filter(r => r.getAttribute('aria-checked') === 'true').map(r => r.getAttribute('data-type') || r.getAttribute('data-choice'));
const pickType = (c, type) => typeRows(c).filter(r => r.getAttribute('data-type') === type)[0].click();
const pickLibs = (c, choice) => libRows(c).filter(r => r.getAttribute('data-choice') === choice)[0].click();
const pickRating = (c, value) => { const s = c.querySelector('#create-rating-select'); s.value = value; s.fire('change'); };

(async () => {
    console.log('\n── Nothing is chosen for you ───────────────────────────────────');
    let env = await openCreate();
    let c = env.content;
    ok('two profile types are offered', typeRows(c).length === 2, typeRows(c).length);
    ok('neither type is chosen', checked(typeRows(c)).length === 0, JSON.stringify(checked(typeRows(c))));
    const sel = c.querySelector('#create-rating-select');
    ok('the age limit shows "Choose…"', sel && sel.value === 'choose', sel && sel.value);
    ok('"Choose…" is the first option', sel && sel.options[0] && sel.options[0].value === 'choose');
    ok('"Choose…" can\'t be chosen again (disabled)', /<option value="choose"[^>]*\bdisabled\b/.test(c.innerHTML));
    ok('the age limit is called "Age limit"', />Age limit</.test(c.innerHTML));
    ok('two library choices, All libraries and Selected libraries',
        libRows(c).map(r => r.getAttribute('data-choice')).join() === 'all,selected');
    ok('they read "All libraries" and "Selected libraries"', />All libraries</.test(c.innerHTML) && />Selected libraries</.test(c.innerHTML));
    ok('neither library choice is chosen', checked(libRows(c)).length === 0, JSON.stringify(checked(libRows(c))));
    const list = c.querySelector('#create-library-list');
    ok('the library list is there', !!list);
    // The stub doesn't read inline styles, so the first state comes from the markup.
    ok('and hidden until Selected libraries is chosen', list && (list.style.display === 'none'
        || (list.style.display === undefined && /id="create-library-list"[^>]*style="display: none;/.test(c.innerHTML))), list && list.style.display);
    ok('the "Select all" box is gone (All libraries is the choice now)', !c.querySelector('#create-select-all-libraries'));
    ok('the "tick nothing for every library" hint is gone', c.innerHTML.indexOf('Tick nothing and this profile sees every library') === -1);
    ok('Create is enabled', !c.querySelector('#create-submit-btn').disabled && !/id="create-submit-btn"[^>]*disabled/.test(c.innerHTML));

    console.log('\n── Create says what is missing ─────────────────────────────────');
    let r = await env.create();
    ok('nothing is sent', !r.sent);
    ok('"Choose a profile type, the libraries and an age limit."', r.error === 'Choose a profile type, the libraries and an age limit.', r.error);
    ok('focus moves to the profile type (the first missing field)', r.focused === 'type:Restricted', r.focused);

    pickType(c, 'Full');
    ok('a type row chooses itself', checked(typeRows(c)).join() === 'Full');
    r = await env.create();
    ok('"Choose the libraries and an age limit."', r.error === 'Choose the libraries and an age limit.', r.error);
    ok('focus moves to the library choice', r.focused === 'libraries:all', r.focused);

    pickLibs(c, 'selected');
    ok('Selected libraries is chosen', checked(libRows(c)).join() === 'selected');
    ok('and the list shows', list.style.display !== 'none', list.style.display);
    r = await env.create();
    ok('"Choose at least one library and an age limit."', r.error === 'Choose at least one library and an age limit.', r.error);
    ok('focus moves to the first library', r.focused === 'library:' + MOVIES, r.focused);

    c.querySelectorAll('.library-checkbox')[1].checked = true;
    r = await env.create();
    ok('"Choose an age limit."', r.error === 'Choose an age limit.', r.error);
    ok('focus moves to the age limit', r.focused === 'rating', r.focused);

    pickRating(c, '10');
    r = await env.create();
    ok('with everything chosen, it is sent', !!r.sent);
    ok('no message', r.error === '', r.error);
    ok('profileType Full', r.sent && r.sent.body.profileType === 'Full', r.sent && r.sent.body.profileType);
    ok('enabledFolders is the ticked library', r.sent && JSON.stringify(r.sent.body.enabledFolders) === JSON.stringify([SHOWS]),
        r.sent && JSON.stringify(r.sent.body.enabledFolders));
    ok('maxParentalRating "10"', r.sent && r.sent.body.maxParentalRating === '10', r.sent && r.sent.body.maxParentalRating);

    pickLibs(c, 'all');
    ok('All libraries hides the list again', list.style.display === 'none', list.style.display);
    pickRating(c, '');
    r = await env.create();
    ok('All libraries sends enabledFolders null', r.sent && r.sent.body.enabledFolders === null, r.sent && JSON.stringify(r.sent.body.enabledFolders));
    ok('No Restrictions sends maxParentalRating null', r.sent && r.sent.body.maxParentalRating === null, r.sent && r.sent.body.maxParentalRating);
    ok('libraries ticked under Selected are not sent with All libraries', r.sent && r.sent.body.enabledFolders === null);

    console.log('\n── The name comes first, in the same sentence ──────────────────');
    // Starkfin-other's wording (samsung-server, 12 Dec): one sentence for everything missing.
    env = await openCreate();
    c = env.content;
    const nameBox = c.querySelector('#create-name-input');
    nameBox.focus = () => { env.focused = 'name'; };
    nameBox.value = '';
    r = await env.create();
    ok('"Enter a name for the profile, and choose a profile type, the libraries and an age limit."',
        r.error === 'Enter a name for the profile, and choose a profile type, the libraries and an age limit.', r.error);
    ok('nothing is sent', !r.sent);
    ok('focus moves to the name', r.focused === 'name', r.focused);
    pickType(c, 'Full'); pickLibs(c, 'all'); pickRating(c, '10');
    r = await env.create();
    ok('only the name missing: "Enter a name for the profile."', r.error === 'Enter a name for the profile.', r.error);
    ok('and focus moves to it', r.focused === 'name', r.focused);
    nameBox.value = '   ';
    r = await env.create();
    ok('spaces are no name', r.error === 'Enter a name for the profile.' && !r.sent, r.error);

    console.log('\n── Keyboard and remote ─────────────────────────────────────────');
    env = await openCreate();
    c = env.content;
    libRows(c).filter(x => x.getAttribute('data-choice') === 'selected')[0].fire('keydown', { key: 'Enter' });
    ok('Enter on Selected libraries chooses it', checked(libRows(c)).join() === 'selected');
    libRows(c).filter(x => x.getAttribute('data-choice') === 'all')[0].fire('keydown', { key: ' ' });
    ok('Space on All libraries chooses it', checked(libRows(c)).join() === 'all');
    ok('the library choices are focusable radios', libRows(c).every(x => x.getAttribute('role') === 'radio' && x.getAttribute('tabindex') === '0'));

    console.log('\n── One allowed option is already chosen ────────────────────────');
    env = await openCreate({ mainLimit: 6 });
    c = env.content;
    let s = c.querySelector('#create-rating-select');
    ok('a main account limited to G: its one age limit is chosen', s.value === '6', s.value);
    ok('no "Choose…"', s.options.every(o => o.value !== 'choose'), JSON.stringify(s.options));
    ok('nothing above the main account\'s limit, and no "No Restrictions"', s.options.map(o => o.value).join() === '6', s.options.map(o => o.value).join());
    pickType(c, 'Restricted'); pickLibs(c, 'all');
    r = await env.create();
    ok('so Create only needs the rest', !!r.sent && r.sent.body.maxParentalRating === '6', r.error);

    env = await openCreate({ mainLimit: 14 });
    s = env.content.querySelector('#create-rating-select');
    ok('a main account limited to PG-13: G, PG and PG-13, nothing chosen',
        s.options.map(o => o.value).join() === 'choose,6,10,14' && s.value === 'choose', s.options.map(o => o.value).join() + ' / ' + s.value);

    // Review of 1.1.17, low 2: the main account's own level between two listed ages is a
    // choice of its own, as the server's clamp made it before.
    env = await openCreate({ mainLimit: 12 });
    c = env.content;
    s = c.querySelector('#create-rating-select');
    ok('a main account limited to 12: G, PG and its own 12', s.options.map(o => o.value).join() === 'choose,6,10,12', s.options.map(o => o.value).join());
    ok('its own level reads "Up to age 12"', /<option value="12" >Up to age 12<\/option>/.test(c.innerHTML), (c.innerHTML.match(/<option value="12"[^<]*/) || [''])[0]);
    pickType(c, 'Full'); pickLibs(c, 'all'); pickRating(c, '12');
    r = await env.create();
    ok('and it is sent', !!r.sent && r.sent.body.maxParentalRating === '12', r.error);
    env = await openCreate({ mainLimit: 3 });
    c = env.content;
    s = c.querySelector('#create-rating-select');
    ok('a main account limited below every listed age: its own level, chosen', s.options.map(o => o.value).join() === '3' && s.value === '3', s.options.map(o => o.value).join() + ' / ' + s.value);
    ok('reading "Up to age 3", not "Current limit"', /<option value="3" selected>Up to age 3<\/option>/.test(c.innerHTML), (c.innerHTML.match(/<option value="3"[^<]*<\/option>/) || [''])[0]);

    env = await openCreate({ libraries: [] });
    c = env.content;
    ok('a main account with no libraries to give: All libraries is chosen', checked(libRows(c)).join() === 'all', JSON.stringify(checked(libRows(c))));
    ok('and Selected libraries isn\'t offered', libRows(c).length === 1, libRows(c).length);

    env = await openCreate({ mainLimit: null });
    s = env.content.querySelector('#create-rating-select');
    ok('a main account with no limit gets "No Restrictions" as a choice', s.options.some(o => o.value === ''));

    console.log('\n── Edit Profile keeps the saved values ─────────────────────────');
    env = setup();
    env.PP.showEditProfileModal(Object.assign({}, KID));
    await env.settle();
    c = env.content;
    const es = c.querySelector('#edit-rating-select');
    ok('the edit form shows the saved age limit', es && es.value === '10', es && es.value);
    ok('with no "Choose…"', es && es.options.every(o => o.value !== 'choose'));
    const editType = c.querySelectorAll('.profile-type-option').filter(x => x.getAttribute('data-prefix') === 'edit');
    ok('the edit form shows the saved type', checked(editType).join() === 'Full', JSON.stringify(checked(editType)));

    console.log('\n── The message in the button bar on older TVs ──────────────────');
    // Review of 1.1.17, low 1: Chromium 68/76 have no flex gap; .jpf-no-flex-gap gives the
    // bar's children their margins, and the message's own rule must not take them away.
    const css = require('fs').readFileSync(require('path').join(__dirname, '..', '..', 'Web', 'styles.css'), 'utf8');
    const block = (css.match(/\.create-error-inline\s*\{[^}]*\}/g) || []);
    ok('the message has a rule of its own', block.length === 1, block.length);
    ok('and it sets no margin, so the no-flex-gap fallback still spaces it', block.length === 1 && !/margin/.test(block[0]), block[0]);

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    if (fails.length) { console.log('FAILED:\n  ' + fails.join('\n  ')); process.exit(1); }
})().catch(e => { console.error(e); process.exit(1); });
