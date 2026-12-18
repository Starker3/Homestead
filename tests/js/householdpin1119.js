// Homestead 1.1.19, the household PIN for Add profile and Manage Profiles is asked
// whenever the main account HAS one, not only when /list says a PIN is REQUIRED.
//
// /list sends requiresPin false on the home network when the main account's PIN bypass applies,
// but /create, /update and /delete check the household PIN whenever one is set (1.1.19 removed the
// switch that let an administrator turn that off). Asking only on requiresPin left masterPin empty
// and Create answered "That isn't the household PIN." with no PIN ever asked. hasPin is what the
// list sends for "a PIN exists"; normalizeProfiles says forms must use it.
//
//   node tests/js/householdpin1119.js [path/to/profiles.js]
'use strict';
const L = require('./_lib');
const src = L.readProfiles();
let pass = 0; const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}
const addAt = src.indexOf("const addCard = overlay.querySelector('.action-add-profile');");
const add = src.slice(addAt, addAt + 1500);
ok('Add profile asks for the household PIN when the main account has one (hasPin), bypass or not',
    /const masterRequiresPin = masterProfile && \(masterProfile\.hasPin \|\| masterProfile\.requiresPin\);/.test(add));
const manageAt = src.indexOf("this.showAlert(t('switcher.manageTitle'),");
const manage = src.slice(manageAt, manageAt + 900);
ok('Manage Profiles does too (its saves and deletes check the household PIN)',
    /if \(masterProfile && \(masterProfile\.hasPin \|\| masterProfile\.requiresPin\)\) \{\s*this\.promptMasterPinEntry\('manage'/.test(manage));
console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
if (fails.length) process.exit(1);
