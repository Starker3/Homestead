/*
 * The manifest on this branch.
 *
 * Jellyfin polls it, reads the checksum, downloads the artefact and refuses to install if
 * the two disagree. Everything here has cost a release:
 *
 *  - two releases shipped with the "0" placeholder still in place and could not be
 *    installed at all;
 *  - 1.1.2, 1.1.4 and 1.1.6 all carry 0b6481f7f56de24f3c9757d67a73f181 — three tags,
 *    three sets of release notes, one binary. Nothing noticed, and nothing could have:
 *    every check in the release workflow asked whether a checksum had been written, never
 *    whether it was new. The workflow now refuses a checksum that already belongs to
 *    another version in the same manifest; this is the standing check that the manifest
 *    in the tree is clean.
 *
 * Run against the file on whichever branch is checked out, so it covers whichever channel
 * is about to be released.
 */
'use strict';

const fs = require('fs');
const path = require('path');
const L = require('./_lib');

let pass = 0;
const fails = [];
function ok(name, cond) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else { fails.push(name); console.log('  FAIL  ' + name); }
}

const MANIFEST = process.argv[4] || path.join(L.ROOT, 'manifest.json');
const raw = fs.readFileSync(MANIFEST, 'utf8').replace(/^﻿/, '');

let doc = null;
try { doc = JSON.parse(raw); } catch (e) { /* reported below */ }

console.log('\n── The manifest is a manifest ──────────────────────────────────');

ok('it parses as JSON', doc !== null);
ok('it is a list of one plugin', Array.isArray(doc) && doc.length === 1);

const versions = (doc && doc[0] && doc[0].versions) || [];
ok('with versions (' + versions.length + ')', versions.length > 0);

// Three releases sharing one artefact went unnoticed for months. This is the only place
// that would have said so before it shipped.
console.log('\n── No two versions ship the same artefact ──────────────────────');

// The three below already shipped and cannot be unshipped. They are listed by name so
// that this check reports every *other* collision loudly rather than being switched off,
// and so that removing one of them from the manifest also removes it from here.
const KNOWN_HISTORICAL = {
    '0b6481f7f56de24f3c9757d67a73f181': ['1.1.2.0', '1.1.4.0', '1.1.6.0']
};

const byChecksum = {};
versions.forEach(function (v) {
    (byChecksum[v.checksum] = byChecksum[v.checksum] || []).push(v.version);
});

let collisions = 0;
Object.keys(byChecksum).forEach(function (sum) {
    const who = byChecksum[sum];
    if (who.length < 2) return;

    const known = KNOWN_HISTORICAL[sum];
    // Matched pairwise against the recorded set, not just by count: a new version joining
    // a known collision is a new bug wearing an old bug's checksum.
    const isExactlyKnown = known
        && known.length === who.length
        && who.every(function (v) { return known.indexOf(v) !== -1; });

    if (isExactlyKnown) {
        console.log('  note  ' + sum + ' is shared by ' + who.join(', ')
                    + ' — already shipped, recorded, cannot be undone');
        return;
    }
    collisions++;
    ok('a checksum is shared by ' + who.join(', ') + ' (' + sum + ') — the build is '
       + 'byte-identical to one that already shipped, so the release notes describe '
       + 'changes that are not in the artefact', false);
});
if (collisions === 0) ok('every version has its own artefact', true);

console.log('\n── Every entry is installable ──────────────────────────────────');

// Exactly one entry may still carry the "0" placeholder: the release being prepared right
// now. The workflow stamps the real checksum when the tag is pushed, so between adding the
// entry and tagging it, the placeholder is the correct content — and refusing it here
// would make CI red on every release commit.
//
// Pinned to the version in the csproj rather than "the newest entry", so it cannot drift
// into a general excuse. Any other placeholder is the bug that made two releases
// uninstallable.
const csproj = fs.readFileSync(path.join(L.ROOT, 'Jellyfin.Plugin.Homestead.csproj'), 'utf8');
const inFlight = (/<Version>([^<]+)<\/Version>/.exec(csproj) || [])[1];
ok('the csproj names a version to release (' + (inFlight || 'none found') + ')', !!inFlight);

// Jellyfin's manifest wants four parts. A three-part csproj version is padded; a
// four-part one is already there. Padding unconditionally made 1.6.0.1 into 1.6.0.1.0,
// which matches no entry — so the release being prepared looked like an unrelated entry
// carrying a placeholder checksum, which is the one thing this file exists to catch.
// release.yml derives the same value the same way.
const pending = inFlight
    ? (inFlight.split('.').length === 4 ? inFlight : inFlight + '.0')
    : null;

// Enumerated one version at a time. An "all checksums look fine" aggregate is exactly the
// shape of check that let two uninstallable releases through.
let placeholders = 0;
versions.forEach(function (v) {
    const sum = String(v.checksum || '');
    const real = /^[0-9a-f]{32}$/i.test(sum) && !/^0+$/.test(sum);

    if (!real && v.version === pending) {
        placeholders++;
        console.log('  note  ' + v.version + ' still has the placeholder — this is the '
                    + 'release being prepared; the workflow stamps it on tag push');
        return;
    }
    ok(v.version + ' has a real checksum, not the placeholder', real);
});

ok('at most one entry is waiting to be stamped (' + placeholders + ')', placeholders <= 1);

// Homestead. The manifest never names upstream. In the private
// repository a version has no download location; in the public one (Starker3/Homestead, staged
// by the publishing script) each published version points at its own release zip on GitHub,
// and nothing else. Every entry targets Jellyfin 12.4.0.
console.log('\n── Homestead: its own catalogue only, Jellyfin 12.4.0 only ────────');

function releaseUrl(full) {
    const tag = full.replace(/\.0$/, '');
    return 'https://github.com/Starker3/Homestead/releases/download/v' + tag + '/Jellyfin.Plugin.Homestead_' + full + '.zip';
}
versions.forEach(function (v) {
    ok(v.version + ' has no sourceUrl, or its own release zip on Starker3/Homestead',
       typeof v.sourceUrl === 'string' && (v.sourceUrl === '' || v.sourceUrl === releaseUrl(v.version)), v.sourceUrl);
    ok(v.version + ' targets Jellyfin 12.4.0.0', v.targetAbi === '12.4.0.0');
});
const urls = raw.match(/https?:\/\/[^"\s]+/g) || [];
ok('the manifest names no URL but those release zips',
   urls.every(function (u) { return versions.some(function (v) { return v.sourceUrl === u; }); }), urls.join(' '));
ok('and nothing of upstream', !/AHouseOfBards\/|ahouseofbards\.github\.io/i.test(raw));
ok('the description says it is the Homestead',
   !!(doc && doc[0] && /Homestead/.test(doc[0].description || '')));
ok('the csproj version (' + pending + ') is the newest entry',
   versions.length >= 1 && versions[0].version === pending);

console.log('\n── The workflow refuses what this file must never contain ──────');

// The manifest being clean today does not stop the next release dirtying it, so the
// guard in the workflow is what keeps it clean. Checked here because a green manifest
// with the guard deleted looks exactly like a green manifest with it.
// The public copy has no release workflow: releases are published by hand there.
const wfPath = path.join(L.ROOT, '.github', 'workflows', 'release.yml');
if (fs.existsSync(wfPath)) {
    const wf = fs.readFileSync(wfPath, 'utf8');
    ok('the release workflow rejects a checksum that already belongs to another version',
       /select\(\.checksum == \$c and \.version != \$v\)/.test(wf));
    ok('and says so as an error rather than a warning',
       /same checksum as/.test(wf) && /::error::/.test(wf));
} else {
    console.log('  note  no release workflow here (the public copy); releases are published by hand');
}

console.log('');
if (fails.length) {
    fails.forEach(function (f) { console.log('   - ' + f); });
    console.log(pass + ' passed, ' + fails.length + ' failed');
    process.exit(1);
}
console.log(pass + ' passed, 0 failed');
