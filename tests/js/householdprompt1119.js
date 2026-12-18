// Homestead 1.1.19, re-check N1: the household PIN prompt (Add profile, Manage Profiles) sends
// household: true to /verify-pin, so the server checks the main account's own PIN with no
// home-network bypass. Opening a profile (or the main account's tile) sends no flag and keeps it.
//
//   node tests/js/householdprompt1119.js [path/to/profiles.js]
'use strict';
const L = require('./_lib');
const src = L.readProfiles();
let pass = 0; const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name + (detail ? ' — ' + detail : '')); }
}
function body(name) {
    const at = src.indexOf(name + ': function');
    return at < 0 ? '' : src.slice(at, src.indexOf('\n        },\n', at));
}
const verifyBodies = (fn) => fn.match(/plugins\/homestead\/verify-pin[\s\S]{0,600}?body: JSON\.stringify\(\{[^}]*\}\)/g) || [];
for (const name of ['promptMasterPinEntry', '_askHouseholdPin']) {
    const posts = verifyBodies(body(name));
    ok(name + ' checks the PIN through /verify-pin', posts.length >= 1, String(posts.length));
    ok('  and every one of its checks sends household: true', posts.length >= 1 && posts.every(p => /household: true/.test(p)),
        posts.map(p => p.slice(-80)).join(' | '));
}
// Opening a profile or the main account's own tile keeps the bypass: no flag outside those two.
let rest = src;
for (const name of ['promptMasterPinEntry', '_askHouseholdPin']) rest = rest.replace(body(name), '');
const others = rest.match(/body: JSON\.stringify\(\{[^}]*household: true[^}]*\}\)/g) || [];
ok('opening a profile sends no flag (it keeps the bypass)', others.length === 0, others.join(' | '));
console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
if (fails.length) process.exit(1);
