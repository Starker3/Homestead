// Who's Watching after 4 hours away (owner decision, 7 Dec; parity with the Starkfin apps'
// InactivityPolicy): for every profile and the main account, never while something is
// playing; checked on load, on becoming visible, and on the first input after the gap;
// the per-profile idle lock for PIN profiles stays as it was.
//
//   node tests/js/away.js [path/to/profiles.js]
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

const HOUR = 3600 * 1000;
function setup(opts) {
    const env = D.loadPlugin(SRC);
    const { PP, sandbox } = env;
    sandbox.ApiClient.getCurrentUserId = () => 'kids';
    sandbox.ApiClient.accessToken = () => 'tok';
    sandbox.localStorage.setItem(PP.config.masterStorageKey, JSON.stringify({ masterUserId: 'main' }));
    if (opts.lastActive !== undefined) sandbox.localStorage.setItem('jellyfin_profiles_last_active', String(opts.lastActive));
    sandbox.window.location.hash = opts.hash || '#/home';
    sandbox.document.getElementById = () => null;
    sandbox.document.querySelectorAll = (sel) => (sel === 'video, audio' && opts.playing ? [{ paused: false, ended: false, currentTime: 5 }] : []);
    env.locked = 0;
    PP.lockActiveProfile = () => { env.locked++; };
    return env;
}
const now = Date.now();
{
    const env = setup({ lastActive: now - 5 * HOUR });
    ok('5 hours away: Who\'s Watching comes back', env.PP._checkAway(now) === true && env.locked === 1);
    ok('and the clock starts again', env.PP._readLastActive() >= now);
}
ok('3 hours away: it doesn\'t', (() => { const e = setup({ lastActive: now - 3 * HOUR }); return !e.PP._checkAway(now) && e.locked === 0; })());
ok('never while something is playing', (() => { const e = setup({ lastActive: now - 9 * HOUR, playing: true }); return !e.PP._checkAway(now) && e.locked === 0; })());
ok('nothing recorded yet: it doesn\'t', (() => { const e = setup({}); return !e.PP._checkAway(now) && e.locked === 0; })());
ok('not on the sign-in page', (() => { const e = setup({ lastActive: now - 5 * HOUR, hash: '#/login' }); return !e.PP._checkAway(now) && e.locked === 0; })());
{
    const env = setup({ lastActive: now - 5 * HOUR });
    env.PP._noteActivity(false);
    ok('the first input after the gap brings it back too', env.locked === 1);
}
{
    const env = setup({ lastActive: now - 10 * 60 * 1000 });
    env.PP._noteActivity(true);
    ok('ordinary input just moves the clock', env.locked === 0 && env.PP._readLastActive() >= now);
}
ok('4 hours, as the apps default', /AWAY_MS: 4 \* 60 \* 60 \* 1000/.test(SRC));
ok('playing counts as activity (media events, captured)', /document\.addEventListener\('timeupdate', note, true\)/.test(SRC));
ok('the per-profile idle lock is still there', /lockoutMinutes/.test(SRC) && /startInactivityTimer: function/.test(SRC));

console.log('\n' + pass + ' passed, ' + fails.length + ' failed');
process.exit(fails.length ? 1 : 0);
