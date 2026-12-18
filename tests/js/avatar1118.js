// Homestead 1.1.18 (owner, 12 Dec): the web's avatar, as the apps do it.
//
//  - No Avatar Color swatches and no "No background" box on Create or Edit Profile. A profile that
//    takes a built-in cartoon takes the cartoon's own colour; a letter avatar gets the default
//    (#00A4DC, what the server gives when the apps send none). An upload keeps the profile's colour,
//    and cut-out pictures are still detected by themselves. A profile's stored colour is kept until
//    its picture changes.
//  - The letter on a coloured circle is dark or white, whichever reads (4.5:1 or better), and so is
//    the create form's "+".
//  - The picture button reads "Choose avatar" with no picture and "Change avatar" with one, with a
//    face icon; the dialog opens at its top.
//
// Runs the real showAddProfileModal and showEditProfileModal against a stub DOM.
//
//   node tests/js/avatar1118.js [path/to/profiles.js]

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

const DEFAULT = '#00A4DC';
const LIBRARY = {
    allowCustomUploads: true,
    avatars: [
        { id: 'starter-hedgehog', displayName: 'Hedgehog', url: '/plugins/homestead/avatars/starter-hedgehog', thumbUrl: '/plugins/homestead/avatars/starter-hedgehog', isStarter: true, group: 'Animals', color: '#E4D6F5' },
        { id: 'starter-ghost', displayName: 'Ghost', url: '/plugins/homestead/avatars/starter-ghost', thumbUrl: '/plugins/homestead/avatars/starter-ghost', isStarter: true, group: 'Fantasy', color: '#6E55AA' }
    ]
};
const KID = { profileUserId: 'kid', profileName: 'Kid', avatarInitial: 'K', isMaster: false, hasPin: false, profileType: 'Full',
    lockoutMinutes: 20, bypassPinOnLocalNetwork: false, allowedDeviceIds: [], enabledFolders: null, allLibraries: true,
    blockedTags: [], allowedTags: [], avatarColor: '#E50914', transparentAvatar: false,
    profileImage: '/plugins/homestead/image/kid?k=1', theme: null };

function setup() {
    const env = D.loadPlugin(SRC);
    const { PP } = env;
    env.setRespond((url) => {
        if (url === 'Users/main') return { status: 200, body: { Policy: { MaxParentalRating: null, EnableAllFolders: true } } };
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
    PP.fetchAvatarSuggestion = () => Promise.resolve(null);
    PP.loadImageFromUrl = () => Promise.reject(new Error('no images in the stub'));
    PP.fetchSharedFormData = () => Promise.resolve({
        libraries: [{ Id: '11111111-1111-1111-1111-111111111111', Name: 'Movies' }],
        devices: [], libraryTags: [], avatarLibrary: LIBRARY, ratings: null
    });
    return env;
}

const item = (c, id) => c.querySelectorAll('.avatar-library-item').filter(b => b.getAttribute('data-id') === id)[0];
const buttonHtml = (html, prefix) => { const at = html.indexOf('id="' + prefix + '-change-picture"'); return at < 0 ? '' : html.slice(at, html.indexOf('</button>', at)); };

async function openCreate() {
    const env = setup();
    env.PP.showAddProfileModal();
    await env.settle();
    const c = env.content;
    c.querySelector('#create-name-input').value = 'Newkid';
    c.querySelectorAll('.profile-type-option').filter(r => r.getAttribute('data-prefix') === 'create')[0].click();
    c.querySelectorAll('.library-choice-option')[0].click();
    const s = c.querySelector('#create-rating-select'); s.value = ''; s.fire('change');
    env.create = async () => {
        env.posts.length = 0;
        c.querySelector('#create-submit-btn').click();
        await env.settle();
        return env.posts.filter(p => p.url === 'plugins/homestead/create')[0];
    };
    return env;
}

async function openEdit() {
    const env = setup();
    env.PP.showEditProfileModal(Object.assign({}, KID));
    await env.settle();
    env.save = async () => {
        env.posts.length = 0;
        env.content.querySelector('#edit-submit-btn').click();
        await env.settle();
        return env.posts.filter(p => p.url === 'plugins/homestead/update')[0];
    };
    return env;
}

function contrast(a, b) {
    const lum = h => { const v = [1, 3, 5].map(i => parseInt(h.slice(i, i + 2), 16) / 255).map(c => (c <= 0.03928 ? c / 12.92 : Math.pow((c + 0.055) / 1.055, 2.4))); return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2]; };
    const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p);
    return (x + 0.05) / (y + 0.05);
}

(async () => {
    console.log('\n── No colour swatches, no "No background" ──────────────────────');
    let env = await openCreate();
    let c = env.content;
    ok('Create Profile has no colour swatches', !/class="color-dot/.test(c.innerHTML) && !c.querySelector('#create-color-group'));
    ok('and no "No background" box', !c.querySelector('#create-transparent-toggle') && !c.querySelector('#create-transparent-row'));
    ok('the "Avatar Color" label is gone', c.innerHTML.indexOf('Avatar Color') === -1);

    console.log('\n── Create: the colour follows the avatar ───────────────────────');
    let sent = await env.create();
    ok('a letter avatar is created with the default colour', !!sent && sent.body.avatarColor === DEFAULT, sent && sent.body.avatarColor);
    ok('the button reads "Choose avatar" with no picture', /Choose avatar/.test(buttonHtml(c.innerHTML, 'create')), buttonHtml(c.innerHTML, 'create').slice(-120));
    ok('with a face icon', />face</.test(buttonHtml(c.innerHTML, 'create')));
    const preview = c.querySelector('#create-image-upload-preview');
    ok('the "+" on the default blue is dark (white is 2.9:1 there)', preview && /^(#000000|#000|rgb\(0, 0, 0\))$/.test(String(preview.style.color)), preview && preview.style.color);

    item(c, 'starter-ghost').click();
    await env.settle();
    sent = await env.create();
    ok('a cartoon gives its own colour (ghost #6E55AA)', !!sent && sent.body.avatarColor === '#6E55AA', sent && sent.body.avatarColor);
    ok('and goes by id, as before', !!sent && sent.body.avatarLibraryId === 'starter-ghost', sent && sent.body.avatarLibraryId);
    const label = c.querySelector('#create-change-picture-label');
    ok('the button then reads "Change avatar"', !!label && label.textContent === 'Change avatar', label && label.textContent);
    ok('the preview takes the cartoon\'s colour', preview && String(preview.style.backgroundColor).toUpperCase() === '#6E55AA', preview && preview.style.backgroundColor);

    item(c, 'starter-hedgehog').click();
    await env.settle();
    sent = await env.create();
    ok('choosing another cartoon changes it (hedgehog #E4D6F5)', !!sent && sent.body.avatarColor === '#E4D6F5', sent && sent.body.avatarColor);

    c.querySelector('#create-clear-profile-image-btn').click();
    await env.settle();
    sent = await env.create();
    ok('removing the picture goes back to the default', !!sent && sent.body.avatarColor === DEFAULT, sent && sent.body.avatarColor);
    ok('and the button back to "Choose avatar"', label && label.textContent === 'Choose avatar', label && label.textContent);

    console.log('\n── Edit: the stored colour stays until the picture changes ─────');
    env = await openEdit();
    c = env.content;
    ok('Edit Profile has no colour swatches', !/class="color-dot/.test(c.innerHTML) && !c.querySelector('#edit-color-group'));
    ok('and no "No background" box', !c.querySelector('#edit-transparent-toggle'));
    ok('with a picture the button reads "Change avatar"', /Change avatar/.test(buttonHtml(c.innerHTML, 'edit')));
    sent = await env.save();
    ok('saving without touching the picture keeps the stored colour (#E50914)', !!sent && sent.body.avatarColor === '#E50914', sent && sent.body.avatarColor);
    item(c, 'starter-hedgehog').click();
    await env.settle();
    sent = await env.save();
    ok('a new cartoon gives its colour', !!sent && sent.body.avatarColor === '#E4D6F5', sent && sent.body.avatarColor);
    c.querySelector('#edit-clear-profile-image-btn').click();
    await env.settle();
    sent = await env.save();
    ok('removing the picture gives the default', !!sent && sent.body.avatarColor === DEFAULT, sent && sent.body.avatarColor);

    console.log('\n── The letter reads on its colour ──────────────────────────────');
    const ink = env.PP.avatarInk;
    ok('avatarInk exists', typeof ink === 'function');
    const bonfire = ['#00A4DC', '#E50914', '#22C55E', '#EAB308', '#A855F7', '#EC4899', '#F97316', '#06B6D4', '#3B82F6',
        '#10B981', '#6366F1', '#8B5CF6', '#D946EF', '#F43F5E', '#14B8A6', '#F59E0B', '#84CC16', '#64748B', '#1F77B4'];
    const cartoons = ['#FFE4B8', '#4D5A8B', '#E4D6F5', '#6E55AA', '#285270', '#3C417D', '#FFFFFF', '#000000', '#777777'];
    const worst = bonfire.concat(cartoons).map(col => [col, ink(col), contrast(col, ink(col))]).sort((a, b) => a[2] - b[2])[0];
    ok('every old swatch, cartoon colour and grey gets 4.5:1 or better', worst[2] >= 4.5, worst.join(' '));
    ok('white on the dark ones (#5A54D6)', ink('#5A54D6') === '#ffffff');
    ok('dark on the light ones (#EAB308)', ink('#EAB308') === '#000000');
    const face = env.PP.avatarFaceStyle('#EAB308', false);
    ok('the circle\'s style carries the ink and no text shadow for dark ink', /color: #000000/.test(face) && /text-shadow: none/.test(face), face);
    ok('a cut-out picture keeps a clear background', /background-color: transparent/.test(env.PP.avatarFaceStyle('#EAB308', true)));
    // Review of 1.1.18: with a cut-out picture nothing is painted behind the letter, so a letter
    // that shows (the picture failed to load) is white on the page, as before 1.1.18.
    ok('a cut-out picture\'s letter is white, whatever the stored colour', /color: #ffffff/.test(env.PP.avatarFaceStyle('#FFE4B8', true)));
    ok('the Settings menu\'s picker starts on the profile\'s own colour',
        /this\.initAvatarPicker\(host, 'own', library, account\.picture, null, \{ enabled: !!account\.transparent, color: account\.color \}\)/.test(SRC));
    const uses = (SRC.match(/this\.avatarFaceStyle\(/g) || []).length;
    ok('Who\'s Watching, the PIN prompt and the Settings menu circle all use it (' + uses + ')', uses >= 3);
    ok('Jellyfin\'s header button letter follows it too (--jpf-initial-ink)', /--jpf-initial-ink/.test(SRC) && /color: var\(--jpf-initial-ink/.test(L.extractCss()));

    console.log('\n── An upload keeps the profile\'s colour ────────────────────────');
    const upload = async (env, prefix) => {
        env.PP.loadImageFromFile = () => Promise.resolve({});
        env.PP.showCropDialog = (img, done) => done({ image: 'data:image/png;base64,AAAA', thumb: null, cutout: false });
        env.content.querySelector('#' + prefix + '-profile-image-file').fire('change', { target: { files: [{ name: 'me.png' }], value: '' } });
        await env.settle();
    };
    env = await openEdit();
    await upload(env, 'edit');
    sent = await env.save();
    ok('Edit: an upload keeps the stored colour (#E50914)', !!sent && sent.body.avatarColor === '#E50914' && /^data:image/.test(sent.body.profileImage || ''), sent && sent.body.avatarColor);
    env = await openCreate();
    item(env.content, 'starter-ghost').click();
    await env.settle();
    await upload(env, 'create');
    sent = await env.create();
    ok('Create: an upload after a cartoon goes back to the default', !!sent && sent.body.avatarColor === DEFAULT, sent && sent.body.avatarColor);

    console.log('\n── "Avatar", everywhere a profile\'s picture is chosen ─────────');
    env = await openCreate();
    ok('the form\'s label reads "Avatar"', /<label>Avatar<\/label>/.test(env.content.innerHTML));
    // 1.1.19: the library-artwork picker, the one picker that said "picture", is removed.
    const menuAt = SRC.indexOf('jpf-menu-choose');
    ok('the Settings menu button reads "Change avatar" or "Choose avatar"',
        /account\.picture \? t\('avatar\.changeAvatar'\) : t\('avatar\.chooseAvatar'\)/.test(SRC.slice(menuAt - 200, menuAt + 400)));
    ok('"Choose a picture" is gone from the Settings menu', SRC.indexOf("t('menu.choosePicture')") === -1);

    console.log('\n── The Settings picker remembers the colour Homestead gave ──────');
    env = setup();
    env.sandbox.localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify([
        { profileUserId: 'main', profileName: 'Bard', avatarColor: '#E50914', transparentAvatar: true, profileImage: null }]));
    env.setRespond((url) => (url === 'plugins/homestead/me/picture'
        ? { status: 200, body: { ProfileImage: '/plugins/homestead/image/main?k=1', AvatarColor: '#6E55AA' } }
        : { status: 200, body: {} }));
    await env.PP._saveOwnPicture({ libraryId: 'starter-ghost' });
    await env.settle();
    const cached = JSON.parse(env.sandbox.localStorage.getItem('jellyfin_profiles_cached_list'))[0];
    ok('the cached list takes the new colour', cached.avatarColor === '#6E55AA', cached.avatarColor);
    ok('and a cartoon is opaque', cached.transparentAvatar === false);
    ok('and the picture', cached.profileImage === '/plugins/homestead/image/main?k=1');

    console.log('\n── The dialog opens at its top ─────────────────────────────────');
    const open = SRC.slice(SRC.indexOf("changeBtn.addEventListener('click'"), SRC.indexOf("changeBtn.addEventListener('click'") + 1200);
    ok('focus moves in without scrolling to the chosen avatar', /preventScroll: true/.test(open));
    ok('and the dialog is scrolled to its top', /scrollTop = 0/.test(open));
    // The form scrolls inside a masked box (the 12px strip under its button bar), and a mask
    // clips everything inside it, fixed dialogs included: the dialog's top was cut off under
    // the page title. While it is open the form's mask is lifted.
    ok('opening it lifts the form\'s mask', /closest\('\.create-profile-container'\)/.test(open) && /classList\.add\('jpf-picture-open'\)/.test(open));
    const closeAt = SRC.indexOf('const closeDialog = (why) => {');
    ok('closing it puts the mask back', /classList\.remove\('jpf-picture-open'\)/.test(SRC.slice(closeAt, closeAt + 600)));
    ok('the sheet lifts it', /\.create-profile-container\.jpf-picture-open\s*\{[^}]*-webkit-mask-image: none;[^}]*mask-image: none;/.test(L.extractCss()));

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    if (fails.length) { console.log('FAILED:\n  ' + fails.join('\n  ')); process.exit(1); }
})().catch(e => { console.error(e); process.exit(1); });
