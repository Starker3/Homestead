// "Forgot the PIN?" on every household-PIN prompt, and the
// reset dialog's wording as in the apps: "Reset the household PIN"; "<main>'s password" with
// the hint "The password <main> uses to sign in to Jellyfin."; "New household PIN" and
// "New household PIN again"; "Reset PIN".
//
//   node tests/js/pinreset1120.js [path/to/profiles.js]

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

const env = D.loadPlugin(SRC);
const PP = env.PP;
const t = (k, p) => PP.t ? PP.t(k, p) : null;

console.log('\n── The wording ─────────────────────────────────────────────────');
const EN = {};
SRC.replace(/'(pinReset\.[A-Za-z]+)':\s*("(?:[^"\\]|\\.)*"|'(?:[^'\\]|\\.)*')/g, (m, k, v) => { EN[k] = v.slice(1, -1).replace(/\\'/g, "'"); return m; });
ok('the link: "Forgot the PIN?"', EN['pinReset.forgot'] === 'Forgot the PIN?', EN['pinReset.forgot']);
ok('the title: "Reset the household PIN"', EN['pinReset.title'] === 'Reset the household PIN');
ok('the password label names the main account: "{name}\'s password"', EN['pinReset.passwordOf'] === "{name}'s password", EN['pinReset.passwordOf']);
ok('with the hint "The password {name} uses to sign in to Jellyfin."', EN['pinReset.passwordHint'] === 'The password {name} uses to sign in to Jellyfin.', EN['pinReset.passwordHint']);
ok('"New household PIN" and "New household PIN again"', EN['pinReset.newPin'] === 'New household PIN' && EN['pinReset.repeatPin'] === 'New household PIN again');
ok('the button: "Reset PIN"', EN['pinReset.reset'] === 'Reset PIN', EN['pinReset.reset']);
const at = SRC.indexOf('showHouseholdPinReset: function');
const dialogSrc = SRC.slice(at, SRC.indexOf('</form>`;', at));
ok('the dialog uses the named label and the hint', /t\('pinReset\.passwordOf', \{ name: escapeHtml\(mainName\) \}\)/.test(dialogSrc) && /t\('pinReset\.passwordHint', \{ name: escapeHtml\(mainName \|\| t\('pinReset\.mainAccount'\)\) \}\)/.test(dialogSrc));
ok('  and the generic label only when the main account has no name', /mainName \?[\s\S]{0,120}: t\('pinReset\.password'\)/.test(dialogSrc));
ok('the hint is tied to the password field (aria-describedby)', /id="jpf-pin-reset-password"[^>]*aria-describedby="jpf-pin-reset-password-hint"/.test(dialogSrc) && /id="jpf-pin-reset-password-hint"/.test(dialogSrc));

console.log('\n── "Forgot the PIN?" on every household-PIN prompt ─────────────');
const pads = SRC.split('this._pinPadHtml({').slice(1).map(s => s.slice(0, 600));
ok('five PIN pads in the script', pads.length === 5, pads.length);
const forgotFlags = pads.map(p => /forgot:\s*([^\n,}]+)/.exec(p)).map(m => m ? m[1].trim() : null);
ok('Add profile / Manage Profiles, the Save-after-Done prompt and Quick Connect\'s household PIN have it', forgotFlags.filter(f => f === 'true').length === 3, forgotFlags.join(' | '));
ok('a profile\'s tile has it only when the profile is the main account (its PIN is the household PIN)', forgotFlags.some(f => /isMaster/.test(f || '')), forgotFlags.join(' | '));
ok('setting a new PIN (Quick Connect, no PIN yet) has none: there is nothing to forget', forgotFlags.filter(f => f === null).length === 1, forgotFlags.join(' | '));

PP.currentProfiles = [
    { profileUserId: 'main', profileName: 'Alex', isMaster: true, hasPin: true },
    { profileUserId: 'kid', profileName: 'Kid', isMaster: false, hasPin: true },
];
PP.beginNavigation = () => 1;
PP.navIsCurrent = () => true;
let opened = 0;
PP.showHouseholdPinReset = () => { opened++; return Promise.resolve(); };
PP.promptPinEntry('main');
ok('the main account\'s tile: "Forgot the PIN?"', /class="jpf-pin-forgot/.test(env.content.innerHTML));
const link = env.content.querySelectorAll('.jpf-pin-forgot')[0];
if (link) link.fire('click');
ok('  and it opens the reset', opened === 1, opened);
PP.promptPinEntry('kid');
ok('another profile\'s tile: none (its own PIN, not the household\'s)', !/jpf-pin-forgot/.test(env.content.innerHTML));

console.log('\n── Translations ────────────────────────────────────────────────');
const fs = require('fs');
const path = require('path');
const dir = path.join(L.ROOT, 'Web', 'i18n');
fs.readdirSync(dir).filter(f => /\.json$/.test(f)).forEach(f => {
    const j = JSON.parse(fs.readFileSync(path.join(dir, f), 'utf8'));
    ok(f + ': the named label and the hint, with {name}', /\{name\}/.test(j['pinReset.passwordOf'] || '') && /\{name\}/.test(j['pinReset.passwordHint'] || ''));
});

console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
if (fails.length) process.exit(1);
