/*
 * Which runtime the plugin is built for, and which build users actually get.
 *
 * Homestead: this private copy targets Jellyfin 12.4.0 on .NET 10
 * and nothing else. Upstream multi-targeted net9.0 and net10.0 for Jellyfin 10.11 and 12.0
 * and shipped the net9.0 build; that is gone here. This harness pins the new contract:
 *
 *   - the csproj declares exactly one framework, net10.0;
 *   - it compiles against the Jellyfin 12.4.0 packages;
 *   - release.yml packages the net10.0 output;
 *   - every C# harness reads $(HomesteadTfm) and defaults to net10.0.
 *
 *   node tests/js/buildtargets.js
 */
'use strict';

const fs = require('fs');
const path = require('path');
const L = require('./_lib');

let pass = 0;
const fails = [];
function ok(name, cond, detail) {
    if (cond) { pass++; console.log('  PASS  ' + name); }
    else {
        fails.push(name + (detail ? '  — ' + detail : ''));
        console.log('  FAIL  ' + name + (detail ? '  — ' + detail : ''));
    }
}

const csproj = fs.readFileSync(path.join(L.ROOT, 'Jellyfin.Plugin.Homestead.csproj'), 'utf8');
// The public copy has no release workflow (releases are published by hand there); its checks are
// skipped, and build/package.sh, which makes every release zip, is checked instead.
const releasePath = path.join(L.ROOT, '.github', 'workflows', 'release.yml');
const release = fs.existsSync(releasePath) ? fs.readFileSync(releasePath, 'utf8') : null;
const packager = fs.readFileSync(path.join(L.ROOT, 'build', 'package.sh'), 'utf8');

// Comments are stripped so the prose explaining the rule cannot satisfy the rule.
const csprojCode = csproj.replace(/<!--[\s\S]*?-->/g, '');
const stripYamlComments = y => y.split('\n').filter(l => !/^\s*#/.test(l)).join('\n');
const releaseCode = release === null ? null : stripYamlComments(release);

console.log('\n── the plugin is built for .NET 10 only ────────────────────────');

ok('the csproj has no <TargetFrameworks> list', !/<TargetFrameworks>/.test(csprojCode));
const tfm = (/<TargetFramework>([^<]+)<\/TargetFramework>/.exec(csprojCode) || [])[1];
ok('it declares <TargetFramework>net10.0</TargetFramework>', tfm === 'net10.0', tfm || 'none');

console.log('\n── against the Jellyfin 12.4.0 packages ────────────────────────');

['Jellyfin.Controller', 'Jellyfin.Model', 'Jellyfin.Common', 'Jellyfin.Extensions'].forEach(pkg => {
    const m = new RegExp('<PackageReference Include="' + pkg.replace('.', '\\.') + '" Version="([^"]+)"').exec(csprojCode);
    ok(pkg + ' is 12.4.0', !!m && m[1] === '12.4.0', m ? m[1] : 'missing');
});

console.log('\n── and the net10.0 build is the one packaged ───────────────────');

ok('build/package.sh packages the net10.0 output',
   /DLL="\$ROOT\/bin\/Release\/net10\.0\/Jellyfin\.Plugin\.Homestead\.dll"/.test(packager));
ok('  and no net9.0 one', packager.indexOf('net9.0') === -1);

// 8 Dec: a version written into package.sh by hand fell behind the project and the next build
// wrote over a frozen release's zip (1.1.2.1, then 1.1.2.2).
const packagerCode = packager.split('\n').filter(l => !/^\s*#/.test(l)).join('\n');
ok('the zip\'s version is read from the project, not written in package.sh',
   /VERSION="\$\(sed -n [^\n]*<Version>[^\n]*Jellyfin\.Plugin\.Homestead\.csproj/.test(packagerCode) && !/VERSION=\d/.test(packagerCode));
ok('  and the zipped meta.json\'s version is written from it, not taken from build/meta.json',
   /sed "s\|\\"version\\": \*\\"\[\^\\"\]\*\\"\|\\"version\\": \\"\$VERSION\\"\|" "\$ROOT\/build\/meta\.json" > "\$STAGE\/meta\.json"/.test(packagerCode)
   && !/cp "\$DLL" "\$ROOT\/build\/meta\.json"/.test(packagerCode));
// Owner, 8 Dec: three-part versions from 1.1.3; Jellyfin's four parts end in .0.
const projV = (/<Version>([^<]+)<\/Version>/.exec(csprojCode) || [])[1];
const infoV = (/<InformationalVersion>([^<]+)<\/InformationalVersion>/.exec(csprojCode) || [])[1];
ok('the project\'s version is x.y.z.0 and what people see is x.y.z (' + projV + ', ' + infoV + ')',
   /^\d+\.\d+\.\d+\.0$/.test(projV || '') && infoV === (projV || '').replace(/\.0$/, ''));
ok('  package.sh refuses a fourth part other than 0, and names the zip with three',
   /grep -Eq '\^\[0-9\]\+\\\.\[0-9\]\+\\\.\[0-9\]\+\\\.0\$'/.test(packagerCode) && /NAME="Jellyfin\.Plugin\.Homestead_\$\{SHOWN\}\.zip"/.test(packagerCode));
const manifestTop = JSON.parse(fs.readFileSync(path.join(L.ROOT, 'manifest.json'), 'utf8'))[0].versions[0];
ok('  the manifest\'s newest is the project\'s four parts, its changelog the three', manifestTop.version === projV && manifestTop.changelog.indexOf('Homestead ' + infoV + ' ') === 0, manifestTop.version);
ok('a zip already there is never replaced unless FORCE=1', /if \[ -e "\$OUT\/\$NAME" \] && \[ "\$\{FORCE:-0\}" != "1" \]; then[\s\S]{0,160}exit 1/.test(packagerCode));
if (releaseCode !== null) {
    const zipLine = (releaseCode.split('\n').find(l => /zip .*Jellyfin\.Plugin\.Homestead\.zip/.test(l)) || '').trim();
    ok('release.yml has a packaging step at all', !!zipLine);
    ok('and it packages the net10.0 output', /bin\/Release\/net10\.0\/Jellyfin\.Plugin\.Homestead\.dll/.test(zipLine),
       zipLine || 'no zip line found');
    ok('not a net9.0 one', zipLine.indexOf('net9.0') === -1, zipLine);
} else {
    console.log('  note  no release workflow here (the public copy)');
}

console.log('\n── the harnesses load the net10.0 build ────────────────────────');

const csDir = path.join(L.ROOT, 'tests', 'cs');
const projects = fs.readdirSync(csDir).filter(d => fs.statSync(path.join(csDir, d)).isDirectory());
ok('there are C# harnesses to check (' + projects.length + ')', projects.length >= 9);

const PINS = [
    ['<TargetFramework> hardcoded to net9.0', /<TargetFramework>\s*net9\.0\s*<\/TargetFramework>/],
    ['a literal net9.0 in a reference path', /bin[\\/]Release[\\/]net9\.0[\\/]/],
    ['a literal "net9.0" in C#', /"net9\.0"/],
    ['a 10.11 Jellyfin package', /Version="10\.11\./]
];
const pinned = [];
const notWired = [];
projects.forEach(name => {
    const dir = path.join(csDir, name);
    const files = fs.readdirSync(dir).filter(f => /\.(csproj|cs)$/.test(f));
    files.forEach(f => {
        const body = fs.readFileSync(path.join(dir, f), 'utf8')
            .replace(/<!--[\s\S]*?-->/g, '')
            .split('\n').filter(l => !/^\s*\/\//.test(l)).join('\n');
        PINS.forEach(([why, re]) => { if (re.test(body)) pinned.push(name + '/' + f + ' (' + why + ')'); });
    });
    const proj = files.find(f => /\.csproj$/.test(f));
    const body = proj ? fs.readFileSync(path.join(dir, proj), 'utf8') : '';
    if (!/\$\(HomesteadTfm\)/.test(body) || !/>net10\.0<\/HomesteadTfm>/.test(body)) notWired.push(name);
});
ok('none of them pins net9.0 or Jellyfin 10.11', pinned.length === 0, pinned.join('; '));
ok('every one reads $(HomesteadTfm) and defaults it to net10.0', notWired.length === 0, notWired.join(', '));

console.log('');
if (fails.length) {
    fails.forEach(f => console.log('   - ' + f));
    console.log(pass + ' passed, ' + fails.length + ' failed');
    process.exit(1);
}
console.log(pass + ' passed, 0 failed');
