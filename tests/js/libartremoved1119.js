// Homestead 1.1.19 (owner, 13 Dec): per-profile library artwork is removed.
//
//  - Edit Profile's Libraries section is a plain list of ticks, as on Create Profile: no
//    Artwork column, no Default/Picture/Hidden choice, no Choose button and no "Choose the
//    artwork on each library tile" switch. Save sends the profile and nothing else.
//  - The script no longer asks for /library-artwork, keeps no cache of it and writes no
//    library-tile stylesheet. A browser that has them from an older version drops them.
//  - The filter (folder pictures hidden from restricted accounts) is server-side and
//    stays; tests/cs/artwork covers it.
//
//   node tests/js/libartremoved1119.js [path/to/profiles.js]

'use strict';
const fs = require('fs');
const path = require('path');
const L = require('./_lib');
const D = require('./_stubdom');

const SRC = L.readProfiles();
const ALL = L.readSourceAndStyles(SRC);

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail !== undefined ? ' — ' + detail : '')); }
}

const LIB_A = '11111111-1111-1111-1111-111111111111';
const LIB_B = '22222222-2222-2222-2222-222222222222';
const KID = { profileUserId: 'kid', profileName: 'Kid', avatarInitial: 'K', isMaster: false, hasPin: false, profileType: 'Full',
    lockoutMinutes: 20, bypassPinOnLocalNetwork: false, enabledFolders: [LIB_A], allLibraries: false,
    blockedTags: [], allowedTags: [], avatarColor: '#E50914', transparentAvatar: false, profileImage: null, theme: null };

function setup() {
    const env = D.loadPlugin(SRC);
    const { PP } = env;
    env.setRespond((url) => {
        if (url === 'Users/main') return { status: 200, body: { Policy: { MaxParentalRating: null, EnableAllFolders: true } } };
        if (url === 'Users/kid') return { status: 200, body: { Policy: { MaxParentalRating: 10, EnableAllFolders: false } } };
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
        libraries: [{ Id: LIB_A, Name: 'Movies' }, { Id: LIB_B, Name: 'Shows' }],
        devices: [], libraryTags: [], avatarLibrary: { allowCustomUploads: true, avatars: [] }, ratings: null
    });
    return env;
}

(async () => {
    console.log('\n── Nothing of it is left in the script, the styles or the strings ─');
    ['library-artwork', 'library-art/', 'libart', 'LibraryArtwork', 'libraryArtwork', 'pickLibraryArtwork',
        'initLibraryArtworkEditor', 'applyLibraryArtwork', 'artworkToggleLabel', 'syncLibraryRowState'].forEach(word => {
        ok('no "' + word + '"', ALL.indexOf(word) === -1, (ALL.indexOf(word) >= 0 ? ALL.substr(Math.max(0, ALL.indexOf(word) - 60), 140) : ''));
    });
    const dir = path.join(__dirname, '..', '..', 'Web', 'i18n');
    fs.readdirSync(dir).filter(f => /\.json$/.test(f)).forEach(f => {
        const keys = Object.keys(JSON.parse(fs.readFileSync(path.join(dir, f), 'utf8')));
        const left = keys.filter(k => /^profileForm\.artwork|^avatar\.libraryArtwork|^errors\.couldNotSaveArtwork|^profileForm\.libraryHeader$/.test(k));
        ok(f + ': no artwork strings', left.length === 0, left.join(', '));
    });

    console.log('\n── Edit Profile: the libraries are ticks, and Save sends the profile ─');
    const env = setup();
    env.PP.showEditProfileModal(Object.assign({}, KID));
    await env.settle();
    const c = env.content;
    const html = c.innerHTML;
    ok('the form is drawn', !!c.querySelector('#edit-name-input'));
    ok('both libraries are ticks', c.querySelectorAll('.library-checkbox').length === 2);
    ok('the profile\'s library is ticked, the other is not',
        c.querySelectorAll('.library-checkbox').filter(b => b.checked).map(b => b.value).join() === LIB_A);
    ok('in a plain list, as on Create Profile', /<div class="library-checklist" id="edit-library-list"/.test(html));
    ok('no Artwork column, choice or switch', !/Artwork|artwork/.test(html.replace(/<[^>]+>/g, ' ')) && !c.querySelector('#edit-libart-toggle'));
    ok('Select all is still there', !!c.querySelector('#edit-select-all-libraries'));
    // Kept from tests/js/mergetest.js, which guarded the merged tick-and-artwork rows.
    ok('the section label is just "Libraries"', /<label style="margin: 0;">\$\{t\('profileForm\.libraries'\)\}<\/label>/.test(SRC));
    ok('each tick sits inside a library-check-label with its name (a remote\'s OK is Enter, which no native checkbox acts on)',
        /<label class="library-check-label">\s*<input type="checkbox" class="library-checkbox" value="\$\{escapeHtml\(String\(lib\.id\)\)\}" \$\{isChecked \? 'checked' : ''\} \/>\s*<span>\$\{escapeHtml\(lib\.name\)\}<\/span>\s*<\/label>/.test(SRC));
    ok('initTVCheckboxes binds that class, and both forms call it',
        SRC.includes("querySelectorAll('.library-check-label')") && (SRC.match(/this\.initTVCheckboxes\(content\)/g) || []).length >= 2);
    const CSS = L.extractCss(SRC);
    const listBody = CSS.slice(CSS.indexOf('.library-checklist {')).split('}')[0];
    ok('the list does not scroll inside the form', !/max-height|overflow/.test(listBody), listBody);
    env.posts.length = 0;
    c.querySelector('#edit-submit-btn').click();
    await env.settle();
    const update = env.posts.filter(p => p.url === 'plugins/homestead/update')[0];
    ok('Save sends the profile', !!update);
    ok('with its library', !!update && JSON.stringify(update.body.enabledFolders || update.body.EnabledFolders) === JSON.stringify([LIB_A]),
        update && JSON.stringify(update.body.enabledFolders));
    ok('and nothing about artwork', env.posts.every(p => !/library-art/.test(p.url)), env.posts.map(p => p.url).join(', '));

    console.log('\n── A browser with an older version\'s artwork drops it ──────────');
    const env2 = setup();
    env2.sandbox.localStorage.setItem('jellyfin_profiles_library_art', JSON.stringify({ userId: 'kid', entries: [{ libraryId: LIB_A, mode: 'none' }] }));
    env2.content.innerHTML = '<style id="profiles-library-art"></style>';
    const style = env2.content.querySelector('#profiles-library-art');
    let removed = false;
    style.remove = () => { removed = true; };
    ok('there is one place that drops it', typeof env2.PP._dropOldTileArt === 'function');
    if (typeof env2.PP._dropOldTileArt === 'function') env2.PP._dropOldTileArt();
    ok('the cached rules are gone', env2.sandbox.localStorage.getItem('jellyfin_profiles_library_art') === null);
    ok('and the tile stylesheet is taken off the page', removed);
    ok('start-up calls it', /this\._step\('_dropOldTileArt', \(\) => this\._dropOldTileArt\(\)\)/.test(SRC));

    console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
    if (fails.length) process.exit(1);
})().catch(e => { console.error(e); process.exit(1); });
