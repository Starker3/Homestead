/*
 * Homestead loader for a bundled Jellyfin web client — the Samsung Tizen app (.wgt).
 *
 * WHY THIS EXISTS. The Tizen app carries its own copy of jellyfin-web, so the server
 * never gets to add Homestead to its index.html. Until now the only way in was to copy
 * profiles.js itself into the package — and a copy is frozen: every Homestead fix meant
 * rebuilding and reinstalling the .wgt, and a copy older than the plugin it talks to
 * is a combination nobody tests. Issue #16 ran for weeks partly because of it.
 *
 * This file goes into the package instead, once. It waits for jellyfin-web to know
 * which server it is talking to, then loads Homestead from that server — the same file a
 * browser gets, at the version the server is running. Updating the plugin updates the
 * television. Rebuilding the package is only ever needed again if this loader changes.
 *
 * HOW TO ADD IT. Copy this file into the package's www/ folder and add one line to
 * www/index.html, just before </body>:
 *
 *     <script src="homestead-loader.js"></script>
 *
 * Full steps are in docs/troubleshooting.md under "Samsung Tizen".
 *
 * WHAT IT TRUSTS (1.1.10). The script runs in the package's own origin,
 * which holds the sign-ins for every server the television knows. So it is loaded only after
 * a sign-in to a server succeeded, only from that server, and never over plain http from an
 * address that isn't private (a home network address, a .local/.lan/.home/.internal name, or
 * a name with no dot). A server reached over http on the internet gets no Homestead: use
 * https. What remains is trust in the server the television signs in to; docs/security.md.
 *
 * WHY ES5. Tizen 4 runs Chromium 56. One token newer than the engine and the whole file
 * fails to parse, silently. tests/js/tizenloader.js runs tests/js/jsbaseline.js on it.
 */
(function () {
    'use strict';

    var SCRIPT_PATH = '/plugins/homestead/profiles.js';
    var SCRIPT_ID = 'homestead-profiles-script';
    var POLL_MS = 500;
    // Ten minutes. Long enough for somebody to pick a server and sign in at the pace a
    // remote allows; after that the app has been left on a screen with no server, and
    // polling for ever would only cost battery.
    var MAX_POLLS = 1200;

    var polls = 0;
    var failures = 0;
    var refused = false;

    /// Whether jellyfin-web has signed in to the server it is connected to: a token and a user.
    function signedIn(api) {
        try {
            var token = typeof api.accessToken === 'function' ? api.accessToken() : api._serverInfo && api._serverInfo.AccessToken;
            var user = typeof api.getCurrentUserId === 'function' ? api.getCurrentUserId() : api._currentUserId;
            return !!token && !!user;
        } catch (e) {
            return false;
        }
    }

    /// Whether a host is on a private network: RFC 1918, loopback and link-local IPv4, IPv6
    /// unique-local, link-local and loopback, the home-network names, or a name with no dot.
    function privateHost(host) {
        host = String(host || '').toLowerCase().replace(/^\[|\]$/g, '');
        var v4 = /^(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})$/.exec(host);
        if (v4) {
            var a = +v4[1], b = +v4[2];
            return a === 10 || a === 127 || (a === 172 && b >= 16 && b <= 31) || (a === 192 && b === 168) || (a === 169 && b === 254);
        }
        if (host.indexOf(':') !== -1) return host === '::1' || /^f[cd][0-9a-f]{2}:/.test(host) || /^fe[89ab][0-9a-f]:/.test(host);
        if (host.indexOf('.') === -1) return host.length > 0;
        return /\.(local|lan|home|internal|home\.arpa)$/.test(host);
    }

    /// Whether Homestead may be loaded from this address: https, or http to a private host.
    function trusted(address) {
        var m = /^(https?):\/\/(\[[^\]]+\]|[^\/:?#]+)/i.exec(address);
        if (!m) return false;
        return m[1].toLowerCase() === 'https' || privateHost(m[2]);
    }

    /// The server jellyfin-web is connected to, without a trailing slash, or null while
    /// it has not chosen one. Read defensively: on the server-selection screen ApiClient
    /// is absent, and its shape has moved between jellyfin-web releases.
    function serverAddress() {
        try {
            var api = window.ApiClient;
            if (!api || !signedIn(api)) return null;
            var address = typeof api.serverAddress === 'function' ? api.serverAddress() : api._serverAddress;
            if (!address) return null;
            address = String(address).replace(/\/+$/, '');
            return /^https?:\/\//i.test(address) ? address : null;
        } catch (e) {
            return null;
        }
    }

    /// A copy of profiles.js put into the package the old way, by its own script tag.
    /// Homestead has no guard against running twice — two copies are two gates and two route
    /// polls — so if one is already there the loader stands aside and says so, rather than
    /// fight it. Removing that tag is the fix, and the docs say to.
    function bundledCopy() {
        var scripts = document.getElementsByTagName('script');
        for (var i = 0; i < scripts.length; i++) {
            var src = scripts[i].getAttribute('src') || '';
            if (scripts[i].id !== SCRIPT_ID && /(^|\/)profiles\.js(\?|#|$)/.test(src)) return src;
        }
        return null;
    }

    function load(address) {
        if (document.getElementById(SCRIPT_ID)) return true;

        var stale = bundledCopy();
        if (stale) {
            if (window.console && console.warn) {
                console.warn('Homestead loader: this package already loads its own copy (' + stale
                    + '), which will not update. Remove that script tag from index.html; '
                    + 'the loader then serves the version on your server.');
            }
            return true;
        }

        var script = document.createElement('script');
        script.id = SCRIPT_ID;
        // No cache-buster. The server answers with the plugin version as its ETag and a
        // five-minute max-age, so a new version arrives on its own and an unchanged one
        // costs a 304.
        script.src = address + SCRIPT_PATH;
        script.onerror = function () {
            // The server could not be reached or has no Homestead. Remove the tag so the
            // next poll can try again — a television often starts before the network.
            if (script.parentNode) script.parentNode.removeChild(script);
            failures++;
            if (failures < 5) setTimeout(tick, POLL_MS * 4);
        };
        (document.head || document.documentElement).appendChild(script);
        return true;
    }

    function tick() {
        var address = serverAddress();
        if (address) {
            if (!trusted(address)) {
                if (!refused && window.console && console.warn) {
                    console.warn('Homestead loader: not loading Homestead from ' + address.replace(/^(https?:\/\/[^\/]+).*$/i, '$1')
                        + ' over plain http from outside your home network. Connect to the server with https.');
                }
                refused = true;
                return;
            }
            load(address);
            return;
        }

        polls++;
        if (polls < MAX_POLLS) setTimeout(tick, POLL_MS);
    }

    tick();
})();
