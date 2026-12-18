(function () {
    'use strict';

    // Told to the inline head script, which is the only other piece of the plugin that
    // runs on a page load. This tag is deferred, so it has finished evaluating before
    // DOMContentLoaded — meaning the absence of this flag at that point is proof the
    // script never loaded, and the head script can stop holding the page hidden for
    // something that is not coming.
    try { window.__jpLoaded = 1; } catch (e) { /* no window: reading the file, not running it */ }

    function escapeHtml(str) {
        if (!str) return '';
        return String(str)
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;")
            .replace(/'/g, "&#039;");
    }

    // Avatar colours and profile images are stored server-side and — through Homestead
    // groups — rendered on *other* accounts' switcher screens. Both are validated on the
    // server, but they are re-validated here so a value predating that validation (or
    // written directly to PluginConfiguration.xml) can never break out of its attribute.

    const HEX_COLOR_RE = /^#[0-9a-fA-F]{6}$/;
    const DEFAULT_AVATAR_COLOR = '#00A4DC';

    /// The shape of what Homestead keeps in the browser (1.1.2). A page that ran another
    /// build, or a browser left open across a server upgrade, starts its caches again rather
    /// than reading what an older build wrote; sign-in state is kept.
    const STORAGE_VERSION = '1.1.2';
    const STORAGE_VERSION_KEY = 'jpf-storage-version';
    const STORAGE_CACHES = ['jellyfin_profiles_cached_list', 'jellyfin_profiles_look', 'jellyfin_profiles_library_art'];
    const SESSION_CACHES = ['jpf-first-avatar'];

    // ── Match Jellyfin ──────────────────────────────────────────────────────────────
    // Homestead's screens wear the colours of the Jellyfin theme on the page: the
    // background it painted, panels tinted from that, dark text on a light background,
    // and its accent. When the background can't be read (transparent all the way up, no
    // element, a value that doesn't parse) they wear the Starkfin look instead, and the
    // administrator can make every screen wear it ("Always use the Starkfin look").
    //
    // Everything below is pure: computed style strings in, CSS strings out, so
    // tests/js/look.js runs it without a page. applyLook reads the page and writes the
    // result onto <html> as --jpf-* custom properties.
    //
    // Contrast is WCAG 2.2 AA: text 4.5:1 against every ground it can sit on (the
    // background, each gradient stop, both panels), focus rings and input edges 3:1. A
    // colour that falls short is moved towards white (dark backgrounds) or black (light
    // ones) until it passes; an accent fill keeps its colour unless no text colour can be
    // read on it.

    /// The Starkfin look: a navy gradient (lighter at the top, as in the apps), two navy
    /// panels, a navy border, near-white text and the indigo accent.
    const STARKFIN_LOOK = {
        bg: '#0f1528',
        bgImage: 'linear-gradient(180deg, #141b30 0%, #0b1020 100%)',
        stops: ['#141b30', '#0b1020'],
        panel: '#121729',
        panel2: '#171d33',
        border: '#232a45',
        text1: '#eef0f7',
        text2: '#b9bfd6',
        // 1.1.18 (owner, 12 Dec): the apps' indigo for fills, and their lighter
        // indigo for accent text on these dark grounds.
        accent: '#5d55e7',
        accentText: '#a09bf5'
    };

    /// A CSS colour as [r, g, b, a] (channels 0-255, alpha 0-1), or null when it is not
    /// one. Takes what getComputedStyle hands back (rgb(), rgba(), the space-separated
    /// form, color(srgb ...)) plus hex and `transparent`.
    function parseCssColor(value) {
        if (typeof value !== 'string') return null;
        const v = value.trim().toLowerCase();
        if (!v) return null;
        if (v === 'transparent') return [0, 0, 0, 0];
        const clamp = (n, lo, hi) => Math.min(hi, Math.max(lo, n));
        let m = /^#([0-9a-f]{3,8})$/.exec(v);
        if (m) {
            let h = m[1];
            if (h.length === 3 || h.length === 4) h = h.split('').map(c => c + c).join('');
            if (h.length !== 6 && h.length !== 8) return null;
            const n = i => parseInt(h.slice(i, i + 2), 16);
            return [n(0), n(2), n(4), h.length === 8 ? n(6) / 255 : 1];
        }
        const alphaOf = s => (/%$/.test(s) ? parseFloat(s) / 100 : parseFloat(s));
        m = /^rgba?\(([^()]*)\)$/.exec(v);
        if (m) {
            const parts = m[1].split(/[\s,/]+/).filter(Boolean);
            if (parts.length < 3 || parts.length > 4) return null;
            const rgb = parts.slice(0, 3).map(s => (/%$/.test(s) ? parseFloat(s) * 2.55 : parseFloat(s)));
            const a = parts.length === 4 ? alphaOf(parts[3]) : 1;
            if (rgb.some(isNaN) || isNaN(a)) return null;
            return rgb.map(c => clamp(c, 0, 255)).concat([clamp(a, 0, 1)]);
        }
        m = /^color\(srgb\s+([^()]*)\)$/.exec(v);
        if (m) {
            const parts = m[1].split(/[\s/]+/).filter(Boolean);
            if (parts.length < 3 || parts.length > 4) return null;
            const rgb = parts.slice(0, 3).map(s => (/%$/.test(s) ? parseFloat(s) / 100 : parseFloat(s)) * 255);
            const a = parts.length === 4 ? alphaOf(parts[3]) : 1;
            if (rgb.some(isNaN) || isNaN(a)) return null;
            return rgb.map(c => clamp(c, 0, 255)).concat([clamp(a, 0, 1)]);
        }
        return null;
    }

    /// [r, g, b, a] back to CSS: rgb() when opaque, rgba() otherwise.
    function cssColor(c) {
        const r = Math.round(c[0]), g = Math.round(c[1]), b = Math.round(c[2]);
        const a = c.length > 3 ? c[3] : 1;
        return a >= 1 ? 'rgb(' + r + ', ' + g + ', ' + b + ')'
            : 'rgba(' + r + ', ' + g + ', ' + b + ', ' + Math.round(a * 1000) / 1000 + ')';
    }

    /// WCAG relative luminance of an opaque colour.
    function relativeLuminance(c) {
        const lin = v => { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4); };
        return 0.2126 * lin(c[0]) + 0.7152 * lin(c[1]) + 0.0722 * lin(c[2]);
    }

    /// WCAG contrast ratio between two opaque colours, 1 to 21.
    function contrastRatio(a, b) {
        const x = relativeLuminance(a), y = relativeLuminance(b);
        return (Math.max(x, y) + 0.05) / (Math.min(x, y) + 0.05);
    }

    /// `a` moved `t` of the way to `b` (0 = a, 1 = b). Opaque.
    function mixColors(a, b, t) {
        return [0, 1, 2].map(i => a[i] + (b[i] - a[i]) * t).concat([1]);
    }

    /// `top` painted over `bottom`, which must be opaque.
    function compositeColor(top, bottom) {
        const a = top.length > 3 ? top[3] : 1;
        return [0, 1, 2].map(i => top[i] * a + bottom[i] * (1 - a)).concat([1]);
    }

    /// True when dark text reads better than white on this colour.
    function isLightGround(c) {
        return contrastRatio(c, [0, 0, 0, 1]) > contrastRatio(c, [255, 255, 255, 1]);
    }

    /// `colour` moved towards `towards` until it reaches `ratio` against every one of
    /// `grounds`. Unchanged when it already does; `towards` itself when nothing short of it
    /// does.
    function ensureContrast(colour, grounds, ratio, towards) {
        // Judged on whole channels, as the colour is written out, so rounding can't take a
        // colour that passed back under the line.
        const whole = c => [Math.round(c[0]), Math.round(c[1]), Math.round(c[2]), 1];
        const passes = c => grounds.every(g => contrastRatio(c, whole(g)) >= ratio);
        if (passes(whole(colour))) return whole(colour);
        for (let t = 0.04; t < 1; t += 0.04) {
            const c = whole(mixColors(colour, towards, t));
            if (passes(c)) return c;
        }
        return whole(towards);
    }

    /// The colours named in a background-image: a gradient's stops, in order. [] for none
    /// and for a picture (url()), whose colours can't be known from here.
    function gradientColors(image) {
        if (typeof image !== 'string' || !/gradient\(/i.test(image)) return [];
        const found = image.match(/rgba?\([^()]*\)|color\(srgb[^()]*\)|#[0-9a-f]{3,8}\b/gi) || [];
        return found.map(parseCssColor).filter(Boolean);
    }

    /// What Jellyfin painted behind the page, from the computed background of each layer,
    /// top first: [{ color, image }] for .backgroundContainer then <html>. Colours are
    /// painted over the layers below them until one is opaque. Returns
    /// { base, grounds, image } — the colour to derive the look from, every colour text
    /// may sit on, and the background-image to repeat ('' for none) — or null when
    /// nothing was painted at all (transparent all the way up, or nothing parsed).
    function resolveJellyfinPaint(layers) {
        const colours = [];
        let image = '';
        let stops = [];
        for (const layer of (Array.isArray(layers) ? layers : [])) {
            if (!layer) continue;
            const img = typeof layer.image === 'string' ? layer.image.trim() : '';
            if (!image && img && img !== 'none') {
                image = img;
                stops = gradientColors(img);
            }
            const c = parseCssColor(layer.color);
            if (c && c[3] > 0) {
                colours.push(c);
                if (c[3] >= 1) break;
            }
        }
        if (!colours.length && !stops.length) return null;

        // Painted bottom up. Nothing opaque underneath means the browser's own canvas,
        // which is white.
        let base = [255, 255, 255, 1];
        for (let i = colours.length - 1; i >= 0; i--) base = compositeColor(colours[i], base);
        if (!colours.length) base = stops.reduce((acc, s) => compositeColor(s, acc), base);

        const grounds = [base].concat(stops.map(s => compositeColor(s, base)));
        if (stops.length) {
            // A gradient covers the colour under it, so the look is derived from the
            // middle of its stops.
            const sum = grounds.slice(1).reduce((acc, g) => [acc[0] + g[0], acc[1] + g[1], acc[2] + g[2]], [0, 0, 0]);
            const n = grounds.length - 1;
            base = [sum[0] / n, sum[1] / n, sum[2] / n, 1];
            grounds.push(base);
        }
        return { base: base, grounds: grounds, image: image };
    }

    /// Every --jpf-* colour token for one ground. `preset` fixes the Starkfin values the
    /// design names; everything else is derived. Returns { light, tokens }.
    function deriveLook(base, grounds, image, accentColour, preset) {
        preset = preset || {};
        const WHITE = [255, 255, 255, 1];
        const BLACK = [0, 0, 0, 1];
        const light = isLightGround(base);
        const ink = light ? BLACK : WHITE;
        const pick = (name, fallback) => parseCssColor(preset[name]) || fallback;

        // On a mid-tone ground a lighter (or darker) panel can leave too little room for
        // the text, so a panel moves away from the text colour until the text reads on it.
        const away = light ? WHITE : BLACK;
        const panel = pick('panel', ensureContrast(light ? mixColors(base, WHITE, 0.65) : mixColors(base, WHITE, 0.05), [ink], 4.6, away));
        const panel2 = pick('panel2', ensureContrast(light ? mixColors(base, BLACK, 0.05) : mixColors(base, WHITE, 0.09), [ink], 4.6, away));
        const border = pick('border', mixColors(base, ink, 0.16));
        const all = grounds.concat([panel, panel2]);

        const text1 = ensureContrast(pick('text1', mixColors(base, ink, 0.92)), all, 4.5, ink);
        const text2 = ensureContrast(pick('text2', mixColors(base, ink, 0.72)), all, 4.5, ink);
        // Built from text2 rather than from the ground, so a tinted look (the Starkfin
        // navy) keeps its tint all the way down.
        const text3 = ensureContrast(mixColors(text2, base, 0.22), all, 4.5, ink);
        // Edges that say "this is a control": inputs, unchecked boxes, outline buttons.
        const control = ensureContrast(mixColors(text2, base, 0.5), all, 3, ink);

        // The fill keeps Jellyfin's colour when some text can be read on it. Otherwise it
        // is darkened (or, for a fill that wants dark text, lightened) until white (or
        // black) reaches 4.5:1.
        let accent = (parseCssColor(accentColour) || parseCssColor(STARKFIN_LOOK.accent)).slice(0, 3).concat([1]);
        let onAccent = contrastRatio(accent, WHITE) >= contrastRatio(accent, BLACK) ? WHITE : BLACK;
        if (contrastRatio(accent, onAccent) < 4.5) {
            accent = ensureContrast(accent, [onAccent], 4.5, onAccent === WHITE ? BLACK : WHITE);
        }
        const accentHover = mixColors(accent, onAccent === WHITE ? BLACK : WHITE, 0.15);
        // Small accent text, ticks and selected outlines: the accent moved until it reads
        // on every ground.
        const accentText = ensureContrast(pick('accentText', accent), all, 4.5, ink);
        const danger = ensureContrast(parseCssColor(light ? '#c92a2a' : '#ff6b6b'), all, 4.5, ink);
        const warn = ensureContrast(parseCssColor(light ? '#b35c00' : '#ffa94d'), all, 4.5, ink);
        const tint = a => cssColor(accent.slice(0, 3).concat([a]));
        const inkA = a => cssColor(ink.slice(0, 3).concat([a]));

        const tokens = {
            '--jpf-bg': cssColor(base),
            '--jpf-bg-image': image || 'none',
            '--jpf-gate-bg': image ? image + ' top / cover no-repeat ' + cssColor(base) : cssColor(base),
            '--jpf-panel': cssColor(panel),
            '--jpf-panel-2': cssColor(panel2),
            '--jpf-border': cssColor(border),
            '--jpf-control-border': cssColor(control),
            '--jpf-text-1': cssColor(text1),
            '--jpf-text-2': cssColor(text2),
            '--jpf-text-3': cssColor(text3),
            '--jpf-ring': cssColor(text1),
            '--jpf-surface-1': inkA(0.04),
            '--jpf-surface-2': inkA(0.07),
            '--jpf-surface-3': inkA(0.12),
            '--jpf-border-1': inkA(0.1),
            '--jpf-border-2': inkA(0.16),
            '--jpf-border-3': inkA(0.28),
            '--jpf-shadow-1': light ? 'rgba(0, 0, 0, 0.08)' : 'rgba(0, 0, 0, 0.2)',
            '--jpf-shadow-2': light ? 'rgba(0, 0, 0, 0.14)' : 'rgba(0, 0, 0, 0.4)',
            '--jpf-shadow-3': light ? 'rgba(0, 0, 0, 0.2)' : 'rgba(0, 0, 0, 0.55)',
            '--jpf-accent': cssColor(accent),
            '--jpf-accent-hover': cssColor(accentHover),
            '--jpf-on-accent': cssColor(onAccent),
            '--jpf-accent-text': cssColor(accentText),
            '--jpf-accent-a08': tint(0.08),
            '--jpf-accent-a18': tint(0.18),
            '--jpf-accent-a30': tint(0.3),
            '--jpf-accent-a40': tint(0.4),
            '--jpf-accent-a50': tint(0.5),
            '--jpf-danger': cssColor(danger),
            '--jpf-warn': cssColor(warn),
            '--jpf-scheme': light ? 'light' : 'dark'
        };
        return { light: light, tokens: tokens };
    }

    /// The look for one page. `paint` is { layers: [{ color, image }, ...], accent } as
    /// read by applyLook; `alwaysStarkfin` is the administrator's switch.
    /// Returns { mode: 'matched' | 'starkfin', light, tokens }.
    function homesteadLook(paint, alwaysStarkfin) {
        const resolved = alwaysStarkfin ? null : resolveJellyfinPaint(paint && paint.layers);
        if (!resolved) {
            const s = STARKFIN_LOOK;
            const stops = s.stops.map(parseCssColor);
            const out = deriveLook(parseCssColor(s.bg), stops.concat([parseCssColor(s.bg)]), s.bgImage, s.accent, s);
            return { mode: 'starkfin', light: out.light, tokens: out.tokens };
        }
        const out = deriveLook(resolved.base, resolved.grounds, resolved.image, paint && paint.accent, null);
        return { mode: 'matched', light: out.light, tokens: out.tokens };
    }

    /// GET plugins/homestead/ratings -> [[score, labels], ...], one entry per age.
    ///
    /// The server reads the rating table of its own Preferred metadata country — the one
    /// Jellyfin scored the library with — so these are that country's ratings and no
    /// others. Not /Localization/ParentalRatings: Jellyfin pads that list with generic
    /// ages the country does not have, and a padded "10" cannot be told from France's
    /// real one. See Configuration/RatingSystems.cs.
    ///
    /// A limit is stored as the score alone, so a profile keeps working whichever labels
    /// are shown. Returns [] for anything unusable, and the caller falls back to the US
    /// list this form always had.
    function ratingChoicesFrom(answer) {
        const list = answer && typeof answer === 'object'
            ? (Array.isArray(answer.ratings) ? answer.ratings : answer.Ratings) : null;
        if (!Array.isArray(list)) return [];
        const seen = {};
        return list.map(r => {
            if (!r || typeof r !== 'object') return null;
            const score = r.score !== undefined ? r.score : r.Score;
            const labels = (r.labels !== undefined ? r.labels : r.Labels) || [];
            if (typeof score !== 'number' || score < 0 || score >= 1000 || seen[score]) return null;
            const names = labels.filter(n => typeof n === 'string' && n.trim()).map(n => n.trim());
            if (!names.length) return null;
            seen[score] = true;
            // Four at most. Canada's 0 alone is E, G, TV-Y and TV-G.
            return [score, names.slice(0, 4).join(' / ')];
        }).filter(Boolean).sort((a, b) => a[0] - b[0]);
    }

    /// A library or user id as the server writes one: 32 hex digits, dashed or not.
    function isGuidLike(value) {
        return /^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$/i.test(String(value || ''));
    }

    function safeColor(color) {
        return HEX_COLOR_RE.test(color || '') ? color : DEFAULT_AVATAR_COLOR;
    }

    /// 1.1.18 (owner, 12 Dec): the letter on an avatar colour is white or black, whichever
    /// reads better; one of the two always reaches 4.5:1. A white letter is
    /// 2.9:1 on the default blue and under 2:1 on yellow.
    function avatarInkFor(color) {
        const c = parseCssColor(safeColor(color));
        return contrastRatio(c, [255, 255, 255, 1]) >= contrastRatio(c, [0, 0, 0, 1]) ? '#ffffff' : '#000000';
    }

    /// The inline style of a round avatar: its colour (none for a cut-out picture) and the
    /// letter's ink, without the light shadow when the ink is dark.
    function avatarFaceCss(color, cutOut) {
        // A cut-out picture has nothing painted behind it, so its letter (shown only when the
        // picture fails to load) sits on the page: white, as before 1.1.18.
        const ink = cutOut ? '#ffffff' : avatarInkFor(color);
        return `background-color: ${cutOut ? 'transparent' : safeColor(color)}; color: ${ink};${ink === '#000000' ? ' text-shadow: none;' : ''}`;
    }

    /// Our image endpoints are stored root-relative, which only resolves when the page was
    /// served by the Jellyfin server. Inside a packaged client — Samsung Tizen bundles the
    /// web client into the app — the origin is the app itself and those requests 404.
    /// ApiClient knows the real server address, so route through it whenever we can.
    function pluginUrl(value) {
        try {
            if (typeof ApiClient !== 'undefined' && ApiClient && typeof ApiClient.getUrl === 'function') {
                const resolved = ApiClient.getUrl(value.replace(/^\//, ''));
                if (resolved) return resolved;
            }
        } catch (e) { /* no ApiClient yet — the relative path is still right in a browser */ }
        return value;
    }

    /// Allows only the three shapes the plugin actually produces: its own image
    /// endpoint, a data:image payload, and an absolute http(s) URL. Anything else
    /// resolves to an empty src rather than being trusted.
    /// 1.1.12: a server error body as the sentence to show. Jellyfin writes a plain-text answer
    /// as a JSON string ("…", with \u0027 for an apostrophe), and a refusal as {error, message};
    /// both are read here, anything else is shown as it is.
    function serverText(text) {
        const s = String(text === null || text === undefined ? '' : text).trim();
        if (s.length >= 2 && s.charAt(0) === '"' && s.charAt(s.length - 1) === '"') {
            try { const v = JSON.parse(s); if (typeof v === 'string') return v; } catch (e) { /* not JSON */ }
        }
        if (s.charAt(0) === '{') {
            try {
                const o = JSON.parse(s);
                const m = o && (o.message || o.Message || o.detail || o.title);
                if (typeof m === 'string') return m;
            } catch (e) { /* not JSON */ }
        }
        return s;
    }

    function safeImageSrc(src) {
        if (!src) return '';
        const value = String(src).trim();
        if (value.startsWith('/plugins/homestead/image/')) return escapeHtml(pluginUrl(value));
        if (value.startsWith('/plugins/homestead/avatars/')) return escapeHtml(pluginUrl(value));
        // 1.1.1: a main account's Jellyfin picture, when Homestead has none of its own.
        if (/^\/Users\/[0-9a-f]{32}\/Images\/Primary(\?[A-Za-z0-9=&._-]+)?$/i.test(value)) return escapeHtml(pluginUrl(value));
        if (/^data:image\/(png|jpeg|jpg|gif|webp);base64,[A-Za-z0-9+/=]+$/i.test(value)) return escapeHtml(value);
        // 1.1.10: no http(s) links. A picture is an upload, a built-in or
        // library avatar, or Jellyfin's own; a link to another site made every household
        // device fetch it there (the server drops old ones at start-up, and refuses new ones).
        return '';
    }

    /// Appends ?size=thumb to one of our own image URLs. Grids and switcher cards ask for
    /// the small rendering; showing twenty full-size avatars would decode tens of megabytes
    /// of bitmap, which is enough to stall the TV browsers this plugin supports.
    /// Remote URLs and data payloads are returned untouched — there is no variant of those.
    function thumbSrc(src) {
        if (!src) return '';
        const value = String(src).trim();
        if (/^\/Users\/[0-9a-f]{32}\/Images\/Primary/i.test(value)) return value + (value.includes('?') ? '&' : '?') + 'fillHeight=256&fillWidth=256&quality=90';
        if (!value.startsWith('/plugins/homestead/image/') && !value.startsWith('/plugins/homestead/avatars/')) return value;
        return value + (value.includes('?') ? '&' : '?') + 'size=thumb';
    }

    /// Markup for the inside of an avatar circle.
    ///
    /// The initial is always rendered, with the picture layered over it. If the image fails
    /// — the file was deleted, the disk is unreadable, a remote host is down — onerror
    /// removes the img and the initial is simply revealed underneath. That is the whole
    /// fallback: no state, no second request, and nothing for a caller to remember to do.
    ///
    /// The containing element must be position:relative (all of ours already are, or are
    /// given it inline at the call site).
    function avatarInner(src, initial, useThumb) {
        const safeInitial = escapeHtml(initial || '?');
        const resolved = safeImageSrc(useThumb ? thumbSrc(src) : src);
        if (!resolved) return safeInitial;
        return safeInitial +
            `<img src="${resolved}" alt="" onerror="this.remove()" ` +
            `style="position:absolute;top:0;left:0;width:100%;height:100%;object-fit:cover;" />`;
    }

    // The profile gate overlay sits at z-index 99999. Anything that has to appear *over*
    // it — alerts, confirmations — must beat that number, or it renders behind a full-screen
    // opaque background and is completely invisible. That produced dead-looking buttons:
    // clicking Save with an invalid PIN fired a validation alert nobody could see.
    const OVERLAY_Z = 99999;
    const DIALOG_Z = OVERLAY_Z + 10;

    // ── Internationalisation ────────────────────────────────────────────────────
    // English lives inline, as the single dependency-free fallback every client can
    // render immediately — no fetch, no flash of untranslated text, works even if the
    // server is briefly unreachable. Every other language is a JSON file the server
    // hands out from Web/i18n/, fetched only for a user whose Jellyfin Display language
    // asks for it: nobody pays for a translation they will not read.
    //
    // To add a language: drop Web/i18n/<code>.json next to fr.json, with the same keys
    // and translated values. That is the whole job — the .csproj takes Web/i18n/*.json
    // as a wildcard, the server lists what it finds embedded, and the line below is
    // rewritten with that list as the script is served. Nothing here needs editing.
    //
    // `node Web/i18n/validate.js` checks a file against the catalogue below before you
    // open the pull request.
    //
    // The empty default is what a copy of this file read straight off disk will use, so
    // reading the raw file always yields English and never a broken fetch.
    let SUPPORTED_LOCALES = []; // __HOMESTEAD_LOCALES__

    /*
     * The stylesheet, spliced in by the server from Web/styles.css.
     *
     * This used to be a 1,400-line template literal right inside injectStyles, and
     * it cost two releases: a code comment containing two backticks ended the literal
     * early, the file still parsed, node --check passed, and the script threw at
     * runtime three calls into startup. 1.5.2 and 1.5.3-beta shipped dead.
     *
     * PublishStyles replaces the marker below with the CSS encoded as a JSON string
     * literal — double-quoted and fully escaped — so nothing in the stylesheet can
     * terminate anything here. The failure mode is gone rather than guarded.
     *
     * The default is an empty string, not the real CSS, so this file is never the
     * place the stylesheet lives. If the marker is ever edited away the replace does
     * nothing and the plugin renders unstyled, which is loud and immediate — unlike a
     * silently truncated literal, which is what got us here.
     */
    let HOMESTEAD_STYLES = ""; // __HOMESTEAD_STYLES__

    const EN_STRINGS = {
        'common.cancel': 'Cancel',
        'common.confirm': 'Confirm',
        'common.back': 'Back',
        'common.done': 'Done',
        'common.save': 'Save',
        'common.ok': 'OK',
        'common.remove': 'Remove',
        'common.add': 'Add',
        'common.selectAll': 'Select all',
        'common.create': 'Create',
        'common.submit': 'Submit',
        'common.unlock': 'Unlock',
        'common.settings': 'Settings',

        'gate.whosWatching': "Who's Watching?",
        'gate.signInMain': 'Sign in to the main account',
        'gate.manageProfiles': 'Manage Profiles',
        'gate.signedIn': 'Signed in',
        'gate.pinProtected': 'PIN Protected',
        'gate.noPin': 'No PIN',
        'gate.addProfile': 'Add Profile',
        'gate.guest': 'Guest',
        'gate.homesteadOf': "{name}'s Homestead",
        'gate.limitReached': '{count}/{max} profiles — limit reached',
        'gate.cantGetPast': "Can't get past this screen?",

        'pin.enterProfilePin': 'Enter Profile PIN',
        'profileForm.profileType': 'Profile type',
        'profileForm.typeFull': 'Full',
        'profileForm.typeFullHint': 'Can change settings and manage other profiles.',
        'profileForm.typeRestricted': 'Restricted',
        'profileForm.typeRestrictedHint': 'Can only change their own subtitles, audio and avatar in Settings.',
        'quickConnect.title': 'Quick Connect',
        'quickConnect.intro': 'Enter the code shown on the other device.',
        'quickConnect.code': 'Code',
        'quickConnect.next': 'Next',
        'quickConnect.approved': 'Approved. The other device is signing in.',
        'quickConnect.setPinFirst': 'Set a household PIN first',
        'quickConnect.setPinBody': 'Approving Quick Connect needs the household PIN. Choose four digits.',
        'quickConnect.confirmPin': 'Enter the same PIN again',
        'quickConnect.pinMismatch': "The PINs didn't match. Try again.",
        'quickConnect.restricted': 'A Restricted profile can\'t approve Quick Connect. Ask someone with a Full profile.',
        'pin.enterMasterPin': 'Enter the household PIN',
        'pin.incorrectPin': 'Incorrect PIN. Please try again.',
        'pin.incorrectMasterPin': 'Incorrect household PIN. Please try again.',

        'avatar.positionYourPicture': 'Position your picture',
        'avatar.dragOrArrows': 'Drag or arrows to move, slider to zoom. Press OK when it looks right.',
        'avatar.usePicture': 'Use picture',
        'avatar.fromThisServer': 'From this server',
        'avatar.fromThisDevice': 'From this device',
        'avatar.uploadPicture': 'Upload a picture',
        'avatar.uploadHint': 'JPEG, PNG, WebP or GIF. You can position and zoom it after choosing.',
        'avatar.adminLimited': 'Your server administrator has limited profile pictures to the set above.',
        'avatar.profilePicture': 'Avatar',
        'avatar.changeAvatar': 'Change avatar',
        'avatar.chooseAvatar': 'Choose avatar',
        'avatar.surpriseMe': 'Surprise me',
        'avatar.keepLetter': 'Keep my letter',
        // The same words as the server's 403 on /create (administrator-not-household).
        'admin.profilesTitle': 'Profiles',
        'pinReset.forgot': 'Forgot the PIN?',
        'pinReset.title': 'Reset the household PIN',
        'pinReset.password': "Main account's password",
        'pinReset.passwordOf': "{name}'s password",
        'pinReset.passwordHint': 'The password {name} uses to sign in to Jellyfin.',
        'pinReset.mainAccount': 'the main account',
        'pinReset.newPin': 'New household PIN',
        'pinReset.repeatPin': 'New household PIN again',
        'pinReset.reset': 'Reset PIN',
        'pinReset.pinsDiffer': "The two PINs aren't the same.",
        'pinReset.pinFormat': 'A PIN must be 4 digits.',
        'pinReset.done': 'The household PIN is changed. Use the new one from now on.',
        'pinReset.askAdmin': "Ask your server's administrator to reset the household PIN.",
        'menuItems.title': 'Extra menu items',
        'menuItems.subtitle': "What other plugins add to Jellyfin's menus",
        'menuItems.hint': "Off by default. Showing an item doesn't let {name} change anything its plugin isn't allowed to change.",
        'menuItems.none': "None found yet. Open Jellyfin's menu page and side menu once in this browser, then come back.",
        'menuItems.needsChanges': "Changes through it need “Allow Restricted profiles to make changes” for {plugin} on the server's Homestead settings.",
        'menuItems.whereMenu': 'Menu page',
        'menuItems.whereDrawer': 'Side menu',
        'menuItems.whereDropdown': 'User menu',
        'menuItems.whereTab': 'Home tab',
        'menuItems.whereHeader': 'Header',
        'menuItems.recent': "Only items seen in the last 30 days are listed. One that's allowed stays allowed.",
        'menuItems.forget': 'Forget',
        'menuItems.forgetLabel': 'Forget {name}',
        'menuItems.forgetFailed': "Couldn't forget it. Try again.",
        'admin.noProfiles': "Administrator accounts can't have profiles. Sign in with the account that will be the household's main account.",
        'avatar.groupAnimals': 'Animals',
        'avatar.groupFantasy': 'Fantasy',
        'avatar.groupSpace': 'Space',
        'avatar.groupNature': 'Nature',
        'avatar.groupFood': 'Food',
        'avatar.avatarLabel': 'Avatar',
        'avatar.zoom': 'Zoom',

        'errors.error': 'Error',
        'errors.validationError': 'Validation Error',
        'errors.savingProfile': 'Error saving profile: {message}',
        'errors.loadProfileDetails': 'Failed to load profile details: {message}',
        'errors.failedDeleteProfile': 'Failed to delete profile',
        'errors.deletingProfile': 'Error deleting profile: {message}',
        'errors.couldNotSaveThat': 'Could not save that.',
        'errors.heicUnsupported': "HEIC photos aren't supported. Export the photo as JPEG first.",
        'errors.svgUnsupported': "SVG images aren't supported. Use a JPEG, PNG, WebP or GIF.",
        'errors.imageTooLarge': 'That image is over 25 MB. Use a smaller one.',
        'errors.fileUnreadable': 'That file could not be read.',
        'errors.imageEmpty': 'That image appears to be empty.',
        'errors.imageFormatUnsupported': "That image format isn't supported. Save it as a JPEG or PNG first.",
        'errors.imageLoadFailed': 'That image could not be loaded.',

        'profileForm.profileName': 'Profile Name',
        'profileForm.namePlaceholder': 'e.g. Kids',
        'profileForm.masterNameHint': 'The main account takes its name from your Jellyfin account.',
        'profileForm.pin': 'PIN',
        'profileForm.pinPlaceholderEmpty': 'Leave empty for no PIN',
        'profileForm.pinPlaceholderNew': 'New PIN',
        'profileForm.pinPlaceholderNone': 'No PIN',
        'profileForm.pinPlaceholderUnprotected': 'Unprotected',
        'profileForm.clearPin': 'Clear PIN',
        'profileForm.householdPinSetHint': '🔒 <strong>This is the household PIN.</strong> Leave blank to keep it, or type a new one to replace it. A household always needs one.',
        'profileForm.pinIsSetHint': '🔒 <strong>A PIN is set.</strong> Leave blank to keep it, type a new one to replace it, or use Clear PIN.',
        'profileForm.pinAdminWarning': "This account administers the server. Its PIN guards this household's profiles and every change to them. It doesn't sign in anywhere on its own, but keep it private.",
        'profileForm.adminMainWarning': "This main account is a server administrator, and this browser keeps its sign-in so you can switch profiles. For a household with children, use a main account that isn't an administrator.",
        'profileForm.noPinSetHint': 'No PIN set. This profile can be opened by anyone who can reach the switcher.',
        'profileForm.bypassPinLan': 'Bypass PIN on local network (LAN)',
        'profileForm.bypassPinHint': 'No PIN prompt on your home network.',
        'profileForm.bypassPinOffHint': "The server owner hasn't allowed this.",
        'profileForm.autoLock': 'Auto-lock after inactivity',
        'profileForm.autoLockHintCreate': 'Only applies when this profile has a PIN set.',
        'profileForm.autoLockHintEdit': 'Only applies when a PIN is set on this profile.',
        'profileForm.lockoutNever': 'Never',
        'profileForm.lockout1Min': '1 minute',
        'profileForm.lockout5Min': '5 minutes',
        'profileForm.lockout5MinDefault': '5 minutes (default)',
        'profileForm.lockout10Min': '10 minutes',
        'profileForm.lockout20Min': '20 minutes',
        'profileForm.lockout30Min': '30 minutes',
        'profileForm.lockout1Hour': '1 hour',
        'profileForm.enabledLibraries': 'Enabled Libraries',
        'profileForm.libraries': 'Libraries',
        'profileForm.librariesInheritHint': 'Tick nothing and this profile sees every library your account does.',
        'profileForm.removeTagAria': 'Remove tag {tag}',
        'profileForm.noTags': 'No tags — this filter is off',
        'profileForm.maximumRating': 'Age limit',
        'profileForm.choose': 'Choose…',
        'profileForm.ratingUpToAge': 'Up to age {score}',
        'profileForm.allLibraries': 'All libraries',
        'profileForm.allLibrariesHint': 'Every library your account has, including ones added later.',
        'profileForm.selectedLibraries': 'Selected libraries',
        'profileForm.selectedLibrariesHint': 'Only the libraries you tick.',
        'profileForm.chooseMissing': 'Choose {list}.',
        'profileForm.enterName': 'Enter a name for the profile.',
        'profileForm.enterNameAndChoose': 'Enter a name for the profile, and choose {list}.',
        'profileForm.missingJoin': '{first} and {last}',
        'profileForm.missingType': 'a profile type',
        'profileForm.missingLibraries': 'the libraries',
        'profileForm.missingOneLibrary': 'at least one library',
        'profileForm.missingRating': 'an age limit',
        'profileForm.noRestrictions': 'No Restrictions',
        'profileForm.ratingG': 'G / TV-G (6+)',
        'profileForm.ratingPG': 'PG / TV-PG (10+)',
        'profileForm.ratingPG13': 'PG-13 / TV-14 (14+)',
        'profileForm.ratingR': 'R / TV-MA (17+)',
        'profileForm.ratingCurrent': 'Current limit (level {score})',
        'profileForm.ratingAge': '{labels} ({score}+)',
        'profileForm.blockedTags': 'Blocked tags',
        'profileForm.blockedTagsHint': 'Hides anything with these tags. A tag on a series or library covers everything inside it.',
        'profileForm.allowedTags': 'Allowed tags',
        'profileForm.allowedTagsHint': '⚠️ Allow-list: if you add any tag here, this profile sees <strong>only</strong> matching items. Untagged content is hidden too.',
        'profileForm.tagPlaceholderAdults': 'e.g. adults',
        'profileForm.tagPlaceholderKids': 'e.g. kids',
        'profileForm.createTitle': 'Create Profile',
        'profileForm.editTitle': 'Edit Profile',
        'profileForm.sectionProfileTitle': 'Profile',
        'profileForm.sectionProfileSubtitle': 'Name, colour, and picture',
        'profileForm.sectionSecurityTitle': 'Security',
        'profileForm.sectionSecuritySubtitle': 'PIN protection and automatic locking',
        'profileForm.sectionLibrariesSubtitle': 'Which libraries this profile can browse',
        'profileForm.sectionRestrictionsTitle': 'Content Restrictions',
        'profileForm.sectionRestrictionsSubtitle': 'Limits applied on top of the libraries above',
        'profileForm.deleteProfile': 'Delete Profile',
        'profileForm.nameRequired': 'Profile name is required.',
        'profileForm.pinMustBeDigits': 'A PIN can only contain digits.',
        'profileForm.pinLengthCreate': 'A PIN must be 4 digits.',
        'profileForm.pinLengthEdit': 'A PIN must be 4 digits — you entered {count}.',
        'profileForm.deleteConfirmMessage': 'Are you sure you want to delete profile "{name}" and its underlying user account? This action is irreversible.',

        'panic.emergencyDisable': 'Emergency disable',
        // 1.1.22 (owner): the switch is server-wide (Plugin.IsPanicDisabled): every account, every browser.
        'panic.dialogBody': "Enter the code your server administrator set. This turns the Homestead profile switcher off for every account on this server until Jellyfin is restarted. In every web browser the profile screen disappears, and each one stays on the account it's signed in to. It doesn't open anyone else's profile.",
        'panic.emergencyCodePlaceholder': 'Emergency code',
        'panic.disable': 'Disable',
        'panic.checking': 'Checking…',
        'panic.tooManyAttempts': 'Too many attempts. Try again in an hour, or restart Jellyfin.',
        'panic.incorrectCode': 'Incorrect code.',
        'panic.disabledTitle': 'Homestead disabled',
        'panic.disabledBody': 'The switcher is off until Jellyfin restarts. Reload the page if anything still looks wrong.',

        'settings.title': 'Settings',
        'settings.switcherStyleTitle': "Who's Watching on start",
        'settings.switcherStyleBody': "Whether Who's Watching opens when you start the app.",

        'switcher.title': "Who's Watching on start",
        'switcher.intro': 'How you reach this screen, for everyone using your account.',
        'switcher.askOnStartup': 'Ask "Who\'s watching?" on startup',
        'switcher.askOnStartupHint': 'Shown once when the app opens — not every time you return to the home screen.',
        'switcher.syncAskAcrossDevices': 'Use the same answer on all my devices',
        'switcher.syncAskAcrossDevicesHint': 'Off, each device decides. On, this device sets them all.',
        'switcher.switchProfile': 'Switch Profile',
        'switcher.reloadFailedTitle': 'Almost there',
        'switcher.reloadFailedBody': 'Close and reopen the app to finish switching profiles.',
        'switcher.notSavedTitle': 'Switch not saved',
        'switcher.notSavedBody': 'This device would not store the change, so you are still signed in as before.',
        'switcher.manageTitle': 'Manage Profiles',
        'switcher.manageNeedsMaster': 'Open {name} first, then choose Manage Profiles.',



        // 1.1.1: Jellyfin's menu page and Profile page.
        'menu.pinOn': 'PIN: On',
        'menu.pinOff': 'PIN: Off',
        'menu.pinReadOnly': 'Only the main account changes it.',
        'menu.pictureSaveFailed': "Couldn't save the picture. {reason}",
        // 1.1.1: Restricted profiles and "Change Kids' settings".
        'restricted.pageNote': "These settings are chosen by the household's main account. Ask the main account to change this.",
        'restricted.saved': 'Saved.',
        'restricted.saveFailed': "Couldn't save. {reason}",
        'manage.sectionTitle': "{name}'s settings",
        'manage.sectionSubtitle': 'Display, Home and the settings of other plugins',
        'manage.changeSettings': "Change {name}'s settings",
        'manage.changeSettingsHint': "Opens Jellyfin's settings as {name} until you press Done, or for 15 minutes without use.",
        'manage.bar': "Changing {name}'s settings",
        'manage.couldNotOpen': "Couldn't open {name}'s settings. {reason}",
    };

    /// The active language's strings. Starts out equal to EN_STRINGS — every lookup
    /// already resolves correctly before loadLocale() has done anything — and is
    /// swapped wholesale, never merged, once a translation arrives: a partial file
    /// would otherwise leave a stale mix of two languages on screen.
    let activeStrings = EN_STRINGS;

    /// Looks up `key`, filling in `{token}` placeholders from `vars`. Falls back to the
    /// English string, then to the key itself, so a translation file missing a newer
    /// key degrades to English rather than showing nothing.
    ///
    /// `vars` values are interpolated as-is: pass already-escaped HTML for anything
    /// that ends up in a template destined for innerHTML, exactly as callers already do
    /// for user-supplied text like profile and device names.
    /// "A", "A and B", "A, B and C": the missing choices Create names.
    function joinMissing(parts) {
        if (parts.length < 2) return parts[0] || '';
        return t('profileForm.missingJoin', { first: parts.slice(0, -1).join(', '), last: parts[parts.length - 1] });
    }

    function t(key, vars) {
        let str = (activeStrings && activeStrings[key]) || EN_STRINGS[key] || key;
        // English possessive: "Kids' settings", not "Kids's settings".
        if (vars && str === EN_STRINGS[key] && /s$/i.test(String(vars.name || ''))) {
            str = str.split("{name}'s").join("{name}'");
        }
        if (vars) {
            Object.keys(vars).forEach(k => {
                str = str.split('{' + k + '}').join(vars[k]);
            });
        }
        return str;
    }

    /// The language Jellyfin is showing this user, as a tag ('fr', 'pt-br'), or '' if
    /// there is nothing to go on.
    ///
    /// Homestead sits inside Jellyfin's own pages, so it speaks the language those pages
    /// do: Settings → Display → Display language. Up to 1.7.0 it used the browser's
    /// language list instead, so a French browser with Jellyfin set to English got
    /// French profile screens around an English page, and the setting did nothing.
    ///
    /// Read in the order jellyfin-web itself decides (src/lib/globalize,
    /// updateCurrentCulture, verified against release-10.11.z):
    ///
    ///   1. The setting. userSettings.language() is stored per device in localStorage
    ///      as '<userId>-language' (appSettings.#getKey). Read directly because <html
    ///      lang> lags it: globalize runs once at import, before anyone is signed in, and
    ///      only catches up on 'localusersignedin', which can land after the gate has
    ///      drawn.
    ///   2. <html lang>, which globalize writes from the same setting. Used when there is
    ///      no user id to read the setting under yet.
    ///   3. "Auto", which is an empty setting: jellyfin-web's getDefaultLanguage, which is
    ///      data-culture (set by the native app shells) and then navigator.language. That
    ///      is the device's language, but only because it is Jellyfin's too. Note it is
    ///      navigator.language, not the navigator.languages list, so a second preference
    ///      Jellyfin never shows does not get picked up here either.
    function jellyfinLanguage() {
        const root = document.documentElement;
        const attr = name => (root && root.getAttribute && root.getAttribute(name)) || '';

        let userId = '';
        try {
            if (typeof ApiClient !== 'undefined' && ApiClient && ApiClient.getCurrentUserId) {
                userId = ApiClient.getCurrentUserId() || '';
            }
        } catch (e) { /* not signed in yet */ }

        let lang = '';
        if (userId) {
            try { lang = localStorage.getItem(userId + '-language') || ''; } catch (e) { /* storage blocked */ }
        } else {
            lang = attr('lang');
        }
        if (!lang) lang = attr('data-culture') || navigator.language || '';

        // globalize.normalizeLocaleName: en_US and en-US are the same language to it.
        return String(lang).replace('_', '-').toLowerCase();
    }

    /// The translation this plugin ships for Jellyfin's language, or null to stay on
    /// English.
    ///
    /// A full tag wins over its base language, so pt-BR picks the Brazilian file when
    /// there is one and falls back to pt when there is not. Slicing to two characters —
    /// which is what this did first — made a regional translation unreachable and would
    /// have handed a pt-BR reader a pt-PT file without either of them choosing that.
    function detectLocale() {
        const tag = jellyfinLanguage();
        if (!tag) return null;

        // Locale codes reach a URL below. They come from the server rather than from
        // anything a visitor controls, but the shape is checked anyway — this is the one
        // place a bad value could turn into a request for something else.
        const have = SUPPORTED_LOCALES
            .filter(c => typeof c === 'string' && /^[a-z]{2,3}(-[a-z0-9]{2,8})*$/i.test(c));
        const lower = have.map(c => c.toLowerCase());

        // Longest match first, dropping one subtag at a time: zh-Hans-CN, then
        // zh-Hans, then zh. Trying only the full tag and the bare language would
        // skip straight past a zh-Hans file for a Jellyfin set to zh-Hans-CN.
        const parts = tag.split('-');
        for (let n = parts.length; n >= 1; n--) {
            const i = lower.indexOf(parts.slice(0, n).join('-'));
            if (i !== -1) return have[i];
        }
        return null;
    }

    /// The locale whose strings are in activeStrings, or null for English. Lets a change
    /// of language that lands on the same file skip the fetch.
    let activeLocale = null;
    /// Bumped on every load, so a slow response for a language the user has since moved
    /// off cannot land on top of the one they moved to.
    let localeLoadSeq = 0;

    /// Fetches the detected locale's strings and swaps them in. Always resolves —
    /// nothing here is worth failing startup over. No detected/supported locale, a
    /// missing file, or a network error all leave English active.
    ///
    /// Runs again whenever Jellyfin's language changes (watchJellyfinLanguage), so it
    /// has to be able to go back to English as well as away from it.
    function loadLocale() {
        const locale = detectLocale();
        const seq = ++localeLoadSeq;
        if (locale === activeLocale) return Promise.resolve();
        if (!locale) {
            activeStrings = EN_STRINGS;
            activeLocale = null;
            return Promise.resolve();
        }

        return fetch(pluginUrl('/plugins/homestead/i18n/' + locale + '.json'))
            .then(res => res.ok ? res.json() : null)
            .then(strings => {
                if (seq !== localeLoadSeq) return;
                if (strings && typeof strings === 'object') {
                    activeStrings = strings;
                    activeLocale = locale;
                }
            })
            .catch(() => { /* stay on what is showing */ });
    }

    /// Calls `onChange` whenever jellyfin-web rewrites <html lang>: on sign-in, sign-out
    /// and when the Display language setting is saved, which does not reload the page.
    /// An attribute observer on one element costs nothing between changes, and nothing
    /// is added to the route poll (see checkRoute). MutationObserver is Chromium 26, well
    /// inside webOS 4.5.
    function watchJellyfinLanguage(onChange) {
        if (typeof MutationObserver === 'undefined' || !document.documentElement) return;
        new MutationObserver(onChange)
            .observe(document.documentElement, { attributes: true, attributeFilter: ['lang'] });
    }

    // The startup cover: the page painted in the gate's background from before the first
    // frame until the gate is on top of it. Normally raised by the head script in
    // index.html (WebInjection.HeadScript), which carries this exact rule; this copy is
    // for a page without it — the Tizen package loads this script from the server long
    // after its own index.html has run. tests/js/gatecover.js fails if the two differ.
    //
    // The colour is the gate's, through --jpf-gate-bg, once applyLook has put the look on
    // the page; before that --jpf-cover-bg, the head script's cached colour; else Jellyfin's
    // dark #101010. The plain colour first is for an engine without custom properties,
    // which would otherwise drop the whole declaration and paint nothing.
    const GATE_COVER_CSS = 'html[data-jpf-cover]::before{position:fixed;top:0;left:0;right:0;bottom:0;z-index:99998;background:#101010;background:var(--jpf-gate-bg,var(--jpf-cover-bg,#101010));content:""}';

    // How long the cover may stay up without the gate arriving. Each holder (the head
    // script, and profiles.js once it starts fetching the list) gets this long; a cover
    // that outlives it comes down and the page shows whatever it has. A flash is the
    // failure this exists to fix; a screen that stays blank is a much worse one.
    const GATE_COVER_MS = 3000;

    const ProfilesPlugin = {
        config: {
            masterStorageKey: 'jellyfin_profiles_master_state',
            activeSessionKey: 'jellyfin_profiles_active_token',
            // Key set before window.location.reload() so the early-hide
            // inline head script can suppress the page flash on the next load.
            switchingKey: 'jpf-sw',
            // The background colour and colour-scheme of the page being left, written
            // alongside switchingKey and read by the head script on the next load. See
            // _captureLeavingBackground.
            backgroundKey: 'jpf-bg',
            // Set when the emergency disable succeeds. profiles.js is served with a
            // five-minute cache, so a reload inside that window can re-run this very script
            // from cache — the marker is what stops it coming back to life.
            panicKey: 'jellyfin_profiles_disabled',
            // Local mirror of the account's gate/native preference, so checkRoute can decide
            // whether to raise the gate without waiting on a request.
            switcherModeKey: 'jellyfin_profiles_switcher_mode',
            // Set only on a device that has been told to keep its own answer to the
            // startup question instead of following the household's. Absent on every
            // device that has never been told otherwise, which is the default.
            deviceGateKey: 'jellyfin_profiles_device_gate',
            // The look each account last had on this browser (its background colour and
            // the "Always use the Starkfin look" switch), so the startup cover and the first
            // paint are already in it. See applyLook.
            lookKey: 'jellyfin_profiles_look',
            // The household main account's own session on this server, kept once the main
            // has signed in here with its password, as the Starkfin apps keep it: it is what
            // Who's Watching lists and switches with while a profile is in use. See
            // _readMainToken.
            mainTokenKey: 'jellyfin_profiles_main_token'
        },
        pluginId: '68bb3508-b0de-4bd6-891d-af10bcb96bbf',
        isManageMode: false,
        masterPin: null,
        cachedProfiles: [],
        currentProfiles: [],
        inactivityTimer: null,
        inactivityEventHandlers: null,
        _pageRevealed: false,
        _switchLock: false,
        _switcherPrefs: null,
        _switcherPrefsLoading: false,
        _panicDisabled: false,
        // Null until the server answers. Only true reveals the emergency link.
        _panicLinkAvailable: null,
        _overlayTrap: null,

        getAuthHeaders: function (token) {
            const apiClient = ApiClient;
            const client = typeof apiClient.appName === 'function' ? apiClient.appName() : (apiClient.appName || apiClient._appName || 'Jellyfin Web');
            const device = typeof apiClient.deviceName === 'function' ? apiClient.deviceName() : (apiClient.deviceName || apiClient._deviceName || 'Chrome');
            const deviceId = typeof apiClient.deviceId === 'function' ? apiClient.deviceId() : (apiClient.deviceId || apiClient._deviceId || '');
            const version = typeof apiClient.appVersion === 'function' ? apiClient.appVersion() : (apiClient.appVersion || apiClient._appVersion || '');

            return {
                'Authorization': `MediaBrowser Client="${client}", Device="${device}", DeviceId="${deviceId}", Version="${version}", Token="${token}"`
            };
        },

        /// Object.assign rather than object spread: spread is Chromium 60, and webOS 4.5
        /// (Chromium 53) rejects the whole file over it.
        jsonHeaders: function (token) {
            return Object.assign({ 'Content-Type': 'application/json' }, this.getAuthHeaders(token));
        },

        /// A one-field dialog. Used where a value has to be typed rather than chosen, which
        /// so far is renaming a device.
        ///
        /// Not window.prompt(): it is blocked in several of the environments this runs in
        /// (and silently returns null in a WebView), it cannot be reached with a D-pad on a
        /// television, and it renders outside the focus trap the rest of the overlay lives
        /// inside. The input is focused and selected on open so a rename is type-and-enter.
        showPromptDialog: function (title, label, initialValue, onSubmit) {
            this.applyLook();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-prompt-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            dialog.style.opacity = '0';

            dialog.innerHTML = `
                <div class="prompt-dialog-content jpf-dialog" role="dialog" aria-modal="true" aria-labelledby="jpf-dialog-title-prompt">
                    <h2 class="jpf-dialog-title" id="jpf-dialog-title-prompt">${escapeHtml(title)}</h2>
                    <label for="profiles-prompt-input" class="jpf-dialog-label">${escapeHtml(label)}</label>
                    <input id="profiles-prompt-input" class="jpf-dialog-input" type="text" maxlength="64" value="${escapeHtml(initialValue || '')}" />
                    <div class="jpf-actions">
                        <button id="prompt-cancel-btn" type="button" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                        <button id="prompt-save-btn" type="button" class="profiles-btn btn-primary">${t('common.save')}</button>
                    </div>
                </div>
            `;

            document.body.appendChild(dialog);
            requestAnimationFrame(() => requestAnimationFrame(() => {
                dialog.style.opacity = '1';
            }));

            const close = () => {
                dialog.style.opacity = '0';
                setTimeout(() => dialog.remove(), 160);
            };

            const input = dialog.querySelector('#profiles-prompt-input');
            const submit = () => {
                const value = (input.value || '').trim();
                if (!value) return;
                close();
                if (typeof onSubmit === 'function') onSubmit(value);
            };

            dialog.querySelector('#prompt-cancel-btn').addEventListener('click', close);
            dialog.querySelector('#prompt-save-btn').addEventListener('click', submit);

            dialog.addEventListener('keydown', (e) => {
                if (e.key === 'Escape') { e.preventDefault(); close(); }
                else if (e.key === 'Enter') { e.preventDefault(); submit(); }
            });

            input.focus();
            input.select();
        },

        /// A dialog that asks which one. `options` is [{ id, name }]; the chosen id is
        /// handed back. Built on a real <select> so a television's D-pad and a phone's
        /// native picker both work without any focus handling of our own.
        showSelectDialog: function (title, message, options, onSubmit) {
            this.applyLook();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-select-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            dialog.style.opacity = '0';

            const choices = options.map(o =>
                `<option value="${escapeHtml(o.id)}">${escapeHtml(o.name)}</option>`).join('');

            dialog.innerHTML = `
                <div class="select-dialog-content jpf-dialog" role="dialog" aria-modal="true" aria-labelledby="jpf-dialog-title-select">
                    <h2 class="jpf-dialog-title" id="jpf-dialog-title-select">${escapeHtml(title)}</h2>
                    <p class="jpf-dialog-text">${escapeHtml(message)}</p>
                    <select id="profiles-select-input" class="jpf-dialog-input">
                        ${choices}
                    </select>
                    <div class="jpf-actions">
                        <button id="select-cancel-btn" type="button" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                        <button id="select-confirm-btn" type="button" class="profiles-btn btn-primary">${t('common.ok')}</button>
                    </div>
                </div>
            `;

            document.body.appendChild(dialog);
            requestAnimationFrame(() => requestAnimationFrame(() => {
                dialog.style.opacity = '1';
            }));

            const close = () => {
                dialog.style.opacity = '0';
                setTimeout(() => dialog.remove(), 160);
            };

            const select = dialog.querySelector('#profiles-select-input');
            dialog.querySelector('#select-cancel-btn').addEventListener('click', close);
            dialog.querySelector('#select-confirm-btn').addEventListener('click', () => {
                const value = select.value;
                close();
                if (value && typeof onSubmit === 'function') onSubmit(value);
            });

            dialog.addEventListener('keydown', (e) => {
                if (e.key === 'Escape') { e.preventDefault(); close(); }
            });

            select.focus();
        },

        showConfirmDialog: function (title, message, onConfirm, onCancel) {
            this.applyLook();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-confirm-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            dialog.style.opacity = '0';

            dialog.innerHTML = `
                <div class="confirm-dialog-content jpf-dialog" role="alertdialog" aria-modal="true" aria-labelledby="jpf-dialog-title-confirm">
                    <h2 class="jpf-dialog-title" id="jpf-dialog-title-confirm">${title}</h2>
                    <p class="jpf-dialog-text">${message}</p>
                    <div class="jpf-actions">
                        <button id="dialog-cancel-btn" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                        <button id="dialog-confirm-btn" class="profiles-btn btn-danger">${t('common.confirm')}</button>
                    </div>
                </div>
            `;

            document.body.appendChild(dialog);
            
            requestAnimationFrame(() => requestAnimationFrame(() => {
                dialog.style.opacity = '1';
            }));

            const closeDialog = () => {
                dialog.style.opacity = '0';
                setTimeout(() => dialog.remove(), 160);
            };

            const confirmBtn = dialog.querySelector('#dialog-confirm-btn');
            const cancelBtn = dialog.querySelector('#dialog-cancel-btn');

            confirmBtn.addEventListener('click', () => {
                closeDialog();
                if (typeof onConfirm === 'function') onConfirm();
            });

            cancelBtn.addEventListener('click', () => {
                closeDialog();
                if (typeof onCancel === 'function') onCancel();
            });

            cancelBtn.focus();
            
            dialog.addEventListener('keydown', (e) => {
                if (e.key === 'ArrowLeft' || e.key === 'ArrowRight') {
                    e.preventDefault();
                    if (document.activeElement === confirmBtn) {
                        cancelBtn.focus();
                    } else {
                        confirmBtn.focus();
                    }
                }
                if (e.key === 'Escape') {
                    e.preventDefault();
                    cancelBtn.click();
                }
            });
        },

        showAlert: function (title, message, onClose) {
            this.applyLook();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-alert-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            dialog.style.opacity = '0';

            dialog.innerHTML = `
                <div class="alert-dialog-content jpf-dialog" role="alertdialog" aria-modal="true" aria-labelledby="jpf-dialog-title-alert">
                    <h2 class="jpf-dialog-title" id="jpf-dialog-title-alert">${title}</h2>
                    <p class="jpf-dialog-text">${message}</p>
                    <div class="jpf-actions jpf-actions-center">
                        <button id="dialog-close-btn" class="profiles-btn btn-primary">${t('common.ok')}</button>
                    </div>
                </div>
            `;

            document.body.appendChild(dialog);
            
            requestAnimationFrame(() => requestAnimationFrame(() => {
                dialog.style.opacity = '1';
            }));

            const closeDialog = () => {
                dialog.style.opacity = '0';
                setTimeout(() => dialog.remove(), 160);
            };

            const closeBtn = dialog.querySelector('#dialog-close-btn');

            closeBtn.addEventListener('click', () => {
                closeDialog();
                if (typeof onClose === 'function') onClose();
            });

            closeBtn.focus();

            dialog.addEventListener('keydown', (e) => {
                if (e.key === 'Escape' || e.key === 'Enter' || e.key === ' ') {
                    e.preventDefault();
                    closeBtn.click();
                }
            });
        },

        /// Writes a token and user into jellyfin-web's own stored credentials, and returns
        /// whether it actually managed to.
        ///
        /// The return value is the point of this function. Everything else about a switch
        /// can succeed — the server issues the token, ApiClient takes it, the page
        /// reloads — and the profile still not be the one that comes back, because this is
        /// the only part that survives the reload. It used to fail silently in two ways,
        /// both of which look from outside exactly like "it lets me pick a profile but
        /// loads my own account anyway", which is issue #16:
        ///
        ///   - The server was matched with `server.Id === currentServerId`, a raw string
        ///     comparison of two GUIDs. Every other id comparison in this file goes
        ///     through normalizeGuid because casing and dashes vary by where the value
        ///     came from. With more than one server stored — an address and a hostname for
        ///     the same box is the common way that happens — a mismatch updated nothing
        ///     and reported nothing.
        ///   - Writing to localStorage can be accepted and discarded (a full quota, a
        ///     television in a private-browsing-like mode). Nothing read it back.
        ///
        /// So: match by id, fall back to the address ApiClient is actually talking to,
        /// fall back to a single stored server, and then read back what was written. The
        /// caller decides what to do with a false; it must not be a reload.
        /// The household this device belongs to, and the session to act as.
        ///
        /// Only the master account's id is stored. Its TOKEN used to be kept here too, in
        /// localStorage, for as long as any profile was in use — so anybody at that browser
        /// with the developer tools open, or any other script running on the page, had the
        /// master account: every PIN, every parental control and every library restriction
        /// on the profiles was a picture over it. Closing the tab even put it back in use
        /// behind the gate.
        ///
        /// Nothing needs it. The server resolves the household from whatever session calls
        /// it, so listing and switching work from a profile's own token, and entering the
        /// master goes through /switch with the master's PIN like entering anything else.
        /// `token` here is simply the session in use now.
        readMasterState: function () {
            let stored = null;
            try {
                stored = JSON.parse(localStorage.getItem(this.config.masterStorageKey) || 'null');
            } catch (e) { /* unreadable: treat as unknown */ }
            if (!stored || !stored.masterUserId) return null;

            let token = null;
            try { token = (typeof ApiClient !== 'undefined' && ApiClient) ? ApiClient.accessToken() : null; } catch (e) { /* no client yet */ }

            // Left behind by an earlier version. Take it out of the browser, and if it is not
            // the session in use, end it on the server too: it is a live master session that
            // nothing on this device should be holding any more.
            if (stored.masterToken) {
                if (stored.masterToken !== token) this._endSession(stored.masterToken);
                this.writeMasterState(stored.masterUserId);
            }

            // The main account's kept session, when this browser has one for this
            // household: Who's Watching then works from a profile as it does in the apps.
            const main = this._readMainToken();
            if (main && this.normalizeGuid(main.userId) === this.normalizeGuid(stored.masterUserId)) {
                return { masterUserId: stored.masterUserId, token: main.token };
            }
            return { masterUserId: stored.masterUserId, token: token };
        },

        // ── The main account's kept session ───────────────────────────────────────────
        // Owner decision, 7 Dec (as changed in 1.1.0): switching
        // works as in the Starkfin apps. When the household's main account has signed in on
        // this browser, its session is kept for this server, and while a profile is in use
        // Who's Watching lists every profile and switches with it (with each profile's PIN,
        // and the household PIN for the main account). It is forgotten on sign-out, when the
        // server rejects it, and when another main account signs in. A browser where the
        // main account never signed in keeps 1.0.5's picker: "continue as me" and "Sign in
        // to the main account". The server's rules are unchanged: /switch only opens a
        // profile for its own main account's token.

        /// { serverId, userId, token } or null: only for this server and this household.
        _readMainToken: function () {
            let raw = null;
            try { raw = JSON.parse(localStorage.getItem(this.config.mainTokenKey) || 'null'); } catch (e) { return null; }
            if (!raw || typeof raw.token !== 'string' || !raw.token || typeof raw.userId !== 'string') return null;
            let server = '';
            try { server = (typeof ApiClient !== 'undefined' && ApiClient && typeof ApiClient.serverId === 'function') ? (ApiClient.serverId() || '') : ''; } catch (e) { /* no client yet */ }
            if (raw.serverId && server && raw.serverId !== server) return null;
            let household = '';
            try { household = (JSON.parse(localStorage.getItem(this.config.masterStorageKey) || 'null') || {}).masterUserId || ''; } catch (e) { /* unknown */ }
            if (household && this.normalizeGuid(household) !== this.normalizeGuid(raw.userId)) return null;
            return raw;
        },

        /// Keeps the main account's session: called when the session in use is the
        /// household's main account (the list says so).
        _storeMainToken: function (token, userId) {
            if (!token || !userId) return;
            const old = this._readMainToken();
            if (old && old.token === token) return;
            let server = '';
            try { server = typeof ApiClient.serverId === 'function' ? (ApiClient.serverId() || '') : ''; } catch (e) { /* none */ }
            try {
                localStorage.setItem(this.config.mainTokenKey, JSON.stringify({
                    serverId: server, userId: this.normalizeGuid(userId), token: token
                }));
            } catch (e) { /* storage blocked: the 1.0.5 picker, nothing worse */ }
        },

        _forgetMainToken: function () {
            try { localStorage.removeItem(this.config.mainTokenKey); } catch (e) { /* blocked */ }
        },

        /// The main account is signed in here, or its session is kept: Manage Profiles,
        /// Add profile and switching to any profile are offered (behind the household PIN
        /// where it is set, as before).
        canActAsMain: function () {
            if (this.isSignedInAsMaster()) return true;
            const st = this.readMasterState();
            const main = this._readMainToken();
            if (!(st && main && st.token === main.token)) return false;
            // Owner decision, 7 Dec (parity item 4): from a profile session only a Full
            // profile is offered Manage Profiles and Add profile, as in the apps' Settings.
            return this.householdRole() === 'full';
        },

        /// Makes the stored master agree with a list the server has just sent.
        ///
        /// The grid groups profiles by this id and the manage check compares against it,
        /// so when it is missing the household's own profiles are drawn as a linked
        /// "<master>'s Homestead" and Manage Profiles tells the master to open the master.
        /// Seen on the iPad app. The list is the server's answer to "whose household is
        /// this" for the session in use — the same rule fetchAndRenderProfiles applies when
        /// it stores the id — so it wins. Only an id is stored, and every action is still
        /// authorised by the server.
        ///
        /// Safe only because no list from a previous account survives to be rendered: the
        /// sign-in screen drops the in-memory one (evaluateFloatingBubbleVisibility).
        _syncMasterFromProfiles: function (masterProfile) {
            if (!masterProfile || !masterProfile.profileUserId) return;
            const st = this.readMasterState();
            if (!st || this.normalizeGuid(st.masterUserId) !== this.normalizeGuid(masterProfile.profileUserId)) {
                this.writeMasterState(masterProfile.profileUserId);
            }
        },

        /// Whether the session in use is the household's master account itself.
        isSignedInAsMaster: function (state) {
            const st = state || this.readMasterState();
            if (!st || typeof ApiClient === 'undefined' || !ApiClient) return false;
            const current = typeof ApiClient.getCurrentUserId === 'function' ? ApiClient.getCurrentUserId() : '';
            return !!current && this.normalizeGuid(current) === this.normalizeGuid(st.masterUserId);
        },

        writeMasterState: function (masterUserId) {
            try {
                localStorage.setItem(this.config.masterStorageKey, JSON.stringify({ masterUserId: masterUserId }));
            } catch (e) { /* full or blocked: the next list fetch writes it again */ }
        },

        /// A server message for the user, in the web's words: a wrong household PIN is the web's
        /// own sentence. 1.1.12: the server says "That isn't the household PIN."; an older one
        /// said "Invalid Master PIN code." (1.1.3), still recognised.
        _pinWording: function (text) {
            return /master\s*pin|^That isn't the household PIN\.$/i.test(String(text || '').trim()) ? t('pin.incorrectMasterPin') : text;
        },

        /// Signs one session out on the server. Best-effort and silent: the token has
        /// already been dropped from this browser, which is what matters here. keepalive,
        /// because the switch that calls this reloads the page straight afterwards, and a
        /// plain request in flight is cancelled by the navigation.
        _endSession: function (token) {
            try {
                if (!token || typeof ApiClient === 'undefined' || !ApiClient || typeof ApiClient.getUrl !== 'function') return;
                fetch(ApiClient.getUrl('Sessions/Logout'), { method: 'POST', headers: this.getAuthHeaders(token), keepalive: true })
                    .catch(() => { /* already gone, or offline */ });
            } catch (e) { /* never worth failing over */ }
        },

        updateStoredCredentials: function (newToken, newUserId) {
            try {
                const credsStr = localStorage.getItem('jellyfin_credentials');
                if (!credsStr) return false;

                const creds = JSON.parse(credsStr);
                if (!creds || !Array.isArray(creds.Servers) || !creds.Servers.length) return false;

                const serverId = this.normalizeGuid(
                    typeof ApiClient.serverId === 'function' ? ApiClient.serverId() : (ApiClient.serverId || ''));
                const address = (typeof ApiClient.serverAddress === 'function' ? ApiClient.serverAddress() : '') || '';
                const sameAddress = (server) => !!address && [server.ManualAddress, server.LocalAddress, server.RemoteAddress]
                    .some(a => a && String(a).replace(/\/+$/, '') === address.replace(/\/+$/, ''));

                // In order, and only one of them applies. Widening the match after a
                // narrower one has already hit would write another server's entry.
                //
                // The second rung is the one that makes a wrong refusal unlikely: the
                // entry to overwrite is the one holding the session being replaced, so the
                // user signed in right now names it even when the id and the address do
                // not. The old code wrote *every* stored server when it had no id, which
                // did make the switch work — by pointing other servers at a token they
                // will not accept.
                const signedIn = this.normalizeGuid(
                    typeof ApiClient.getCurrentUserId === 'function' ? ApiClient.getCurrentUserId() : '');
                let targets = creds.Servers.filter(s => serverId && this.normalizeGuid(s.Id) === serverId);
                if (!targets.length) targets = creds.Servers.filter(s => signedIn && this.normalizeGuid(s.UserId) === signedIn);
                if (!targets.length) targets = creds.Servers.filter(sameAddress);
                if (!targets.length && creds.Servers.length === 1) targets = creds.Servers.slice();
                if (!targets.length) {
                    console.error('Homestead: none of the stored servers is the one being switched on.');
                    return false;
                }

                targets.forEach(server => {
                    server.AccessToken = newToken;
                    server.UserId = newUserId;
                });
                localStorage.setItem('jellyfin_credentials', JSON.stringify(creds));

                // Read back. A write that was accepted and dropped leaves the old token in
                // place, and the reload would sign back in as whoever was there before.
                const saved = JSON.parse(localStorage.getItem('jellyfin_credentials') || 'null');
                return !!(saved && Array.isArray(saved.Servers)
                    && saved.Servers.some(s => s.AccessToken === newToken && s.UserId === newUserId));
            } catch (e) {
                console.error("Homestead: Stored credentials update failed:", e);
                return false;
            }
        },

        normalizeGuid: function (guid) {
            if (!guid) return '';
            return guid.toString().toLowerCase().replace(/[^a-z0-9]/g, '');
        },

        /// Registers a document-level listener that is torn down the next time a modal is
        /// rendered.
        ///
        /// The create/edit forms attach a document click handler to close the device dropdown.
        /// Those were added on every render and never removed, so each open/close cycle left
        /// another live closure bound to `document`, each capturing a now-detached modal. After
        /// a few passes every click on the page ran a growing pile of stale handlers — which
        /// showed up as clicks taking seconds to register, getting worse the longer the tab
        /// stayed open.
        addManagedDocumentListener: function (type, handler, options) {
            if (!this._managedDocListeners) this._managedDocListeners = [];
            document.addEventListener(type, handler, options);
            this._managedDocListeners.push({ type, handler, options });
        },

        /// Drops every listener registered via addManagedDocumentListener. Safe to call when
        /// none are outstanding.
        clearManagedDocumentListeners: function () {
            if (!this._managedDocListeners) return;
            this._managedDocListeners.forEach(({ type, handler, options }) => {
                document.removeEventListener(type, handler, options);
            });
            this._managedDocListeners = [];
        },

        /// Normalizes the /list response into the camelCase shape the UI uses.
        /// ASP.NET may serialize either casing depending on server configuration, so every
        /// field is read both ways. Single definition — adding a field here reaches every
        /// caller, which two hand-maintained copies of this map did not.
        normalizeProfiles: function (profiles) {
            const pick = (p, name, fallback) => {
                const upper = name.charAt(0).toUpperCase() + name.slice(1);
                if (p[name] !== undefined && p[name] !== null) return p[name];
                if (p[upper] !== undefined && p[upper] !== null) return p[upper];
                return fallback;
            };

            // Whether the server owner allows the local-network PIN bypass at all.
            // Every entry carries it; the forms read the last one seen.
            this.lanPinBypassAllowed = (profiles || []).some(p => pick(p, 'lanPinBypassAllowed', false) === true);

            return (profiles || []).map(p => ({
                lanPinBypassAllowed: pick(p, 'lanPinBypassAllowed', false) === true,
                profileUserId: pick(p, 'profileUserId', null),
                profileName: pick(p, 'profileName', ''),
                avatarInitial: pick(p, 'avatarInitial', '?'),
                avatarColor: pick(p, 'avatarColor', DEFAULT_AVATAR_COLOR),
                // Cut-out picture: paint no colour behind it (issue #23).
                transparentAvatar: pick(p, 'transparentAvatar', false),
                // Full or Restricted. Only an explicit Restricted restricts (ruling 7 Dec, 1.1.1):
                // a profile with no type, or an older server that sends none, is Full.
                profileType: pick(p, 'profileType', 'Full') === 'Restricted' ? 'Restricted' : 'Full',
                requiresPin: pick(p, 'requiresPin', false),
                // "A PIN exists" — distinct from requiresPin, which is false on the LAN when
                // the bypass is enabled. Forms must use this one.
                hasPin: pick(p, 'hasPin', false),
                isMaster: pick(p, 'isMaster', false),
                // Sent for masters only, and used for one thing: warning that this PIN
                // opens an account which can reach server settings. A sub-profile is never
                // created with administrator rights, so it is always false for one.
                isAdministrator: pick(p, 'isAdministrator', false),
                lockoutMinutes: pick(p, 'lockoutMinutes', 5),
                maxSubProfiles: pick(p, 'maxSubProfiles', 5),
                bypassPinOnLocalNetwork: pick(p, 'bypassPinOnLocalNetwork', false),
                enabledFolders: pick(p, 'enabledFolders', []),
                allLibraries: pick(p, 'allLibraries', false),
                blockedTags: pick(p, 'blockedTags', []),
                allowedTags: pick(p, 'allowedTags', []),
                // 1.1.2: plugin menu items a Restricted profile may see.
                allowedMenuItems: pick(p, 'allowedMenuItems', []),
                isHomestead: pick(p, 'isHomestead', false),
                // Homestead: whether the server would open this tile for whoever is
                // signed in. A profile's token can only reopen itself.
                canOpen: pick(p, 'canOpen', true),
                profileImage: pick(p, 'profileImage', null),
                masterUserId: pick(p, 'masterUserId', null)
            }));
        },

        initTVCheckboxes: function (container) {
            container.querySelectorAll('.library-check-label').forEach(label => {
                if (!label.hasAttribute('tabindex')) {
                    label.setAttribute('tabindex', '0');
                }
                if (label._tvInit) return;
                label._tvInit = true;

                label.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') {
                        e.preventDefault();
                        const checkbox = label.querySelector('input[type="checkbox"]');
                        if (checkbox) {
                            checkbox.checked = !checkbox.checked;
                            checkbox.dispatchEvent(new Event('change'));
                        }
                    }
                });
            });
        },

        /// Wraps a group of form fields in a titled, self-contained section.
        /// The create/edit forms grew field-by-field in the order features were added, which
        /// left unrelated controls adjacent and gave no landmarks to scroll by — worst on
        /// phones, where the form is several screens long. Sections give each group a heading
        /// and one-line purpose, and are plain blocks (no collapsing) so D-pad focus order on
        /// TV stays linear and predictable.
        renderSection: function (icon, title, subtitle, bodyHtml) {
            return `
                <section class="profile-section">
                    <div class="profile-section-header">
                        <span class="material-icons profile-section-icon" aria-hidden="true">${icon}</span>
                        <div class="profile-section-heading">
                            <h2 class="profile-section-title">${escapeHtml(title)}</h2>
                            <span class="profile-section-subtitle">${escapeHtml(subtitle)}</span>
                        </div>
                    </div>
                    <div class="profile-section-body">${bodyHtml}</div>
                </section>
            `;
        },

        /// 1.1.18: the letter's ink on an avatar colour (white or black), for tests and
        /// every circle that draws a letter.
        avatarInk: function (color) {
            return avatarInkFor(color);
        },

        /// The inline style of a round avatar (colour and letter ink). `cutOut`: a picture
        /// with no background.
        avatarFaceStyle: function (color, cutOut) {
            return avatarFaceCss(color, !!cutOut);
        },

        /// Full or Restricted (owner, 7 Dec; 1.1.0), in the apps' words. Two rows to choose
        /// from, as Switcher Style's are; a household's main account is always Full and
        /// gets no choice.
        ///
        /// `current` null is a new profile, which starts with neither
        /// chosen (owner, 12 Dec); Create then asks for one.
        renderProfileTypePicker: function (prefix, current) {
            const chosen = current === null ? null : (current === 'Restricted' ? 'Restricted' : 'Full');
            const option = (value, icon, title, body) => `
                <div class="profile-type-option jpf-choice focusable" data-prefix="${prefix}" data-type="${value}" tabindex="0" role="radio"
                     aria-checked="${chosen === value}">
                    <span class="material-icons jpf-choice-icon" aria-hidden="true">${icon}</span>
                    <div style="flex: 1 1 auto; min-width: 0;">
                        <div style="font-weight: 700; font-size: 1rem; margin-bottom: 4px;">${title}</div>
                        <div style="font-size: 0.85rem; color: var(--jpf-text-2); line-height: 1.5;">${body}</div>
                    </div>
                </div>
            `;
            return `
                <div class="form-group" id="${prefix}-type-group">
                    <label id="${prefix}-type-label">${t('profileForm.profileType')}</label>
                    <div role="radiogroup" aria-labelledby="${prefix}-type-label" style="display: flex; flex-direction: column; gap: var(--jpf-gap);">
                        ${option('Restricted', 'lock_person', t('profileForm.typeRestricted'), t('profileForm.typeRestrictedHint'))}
                        ${option('Full', 'manage_accounts', t('profileForm.typeFull'), t('profileForm.typeFullHint'))}
                    </div>
                </div>
            `;
        },

        /// The chosen type, read when the form is saved; undefined when there is no choice
        /// (the main account's form), which the server reads as "unchanged".
        readProfileType: function (container, prefix) {
            const rows = Array.prototype.slice.call(container.querySelectorAll('.profile-type-option'))
                .filter(r => r.getAttribute('data-prefix') === prefix);
            const on = rows.find(r => r.getAttribute('aria-checked') === 'true');
            return on ? on.getAttribute('data-type') : undefined;
        },

        /// Wires the two rows; returns () => the chosen type.
        bindProfileTypePicker: function (container, prefix) {
            const rows = Array.prototype.slice.call(container.querySelectorAll('.profile-type-option'))
                .filter(r => r.getAttribute('data-prefix') === prefix);
            if (!rows.length) return () => undefined;
            const pick = (row) => rows.forEach(r => r.setAttribute('aria-checked', String(r === row)));
            rows.forEach(row => {
                row.addEventListener('click', () => pick(row));
                row.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick(row); }
                });
            });
            return () => {
                const on = rows.find(r => r.getAttribute('aria-checked') === 'true');
                return on ? on.getAttribute('data-type') : undefined;
            };
        },

        // ── Tag filtering ───────────────────────────────────────────────────────────
        // Jellyfin matches blocked/allowed tags against an item's inherited tags, so a tag
        // on a series or a whole library applies to everything inside it.

        /// Fetches the distinct tags present in the master's libraries, for the suggestion
        /// list. Degrades to an empty list — the inputs stay usable as free text.
        // ── Navigation ──────────────────────────────────────────────────────

        /// Ticket for the screen currently being asked for.
        ///
        /// Opening a form fires network requests and only draws when they return.
        /// Nothing used to stop a second navigation in the meantime, and nothing
        /// stopped the first response drawing itself over whatever had replaced it —
        /// so clicking Manage Profiles and then Switcher Style showed Switcher Style,
        /// then silently replaced it with Manage Profiles seconds later.
        ///
        /// Every screen change takes a ticket. An async render compares its ticket
        /// before touching the DOM and drops the response if the user has moved on.
        _navTicket: 0,

        /// Claims the screen. Call from anything that replaces the modal contents,
        /// including synchronous renders — those are exactly what a slow form loses
        /// the race to.
        beginNavigation: function () {
            return ++this._navTicket;
        },

        /// True while the ticket still owns the screen.
        navIsCurrent: function (ticket) {
            return ticket === this._navTicket;
        },

        // ── Shared form data ────────────────────────────────────────────────

        /// Cached answer to the four requests that are the same for every profile.
        ///
        /// Add and Edit Profile each fired five requests and waited for all of them.
        /// Only one — Users/{id} — is about the profile you clicked; the available
        /// libraries, the library tags and the avatar library (1.1.19: no device list)
        /// belong to the account and were refetched in full every single time.
        _sharedForm: null,

        /// Fetches them once per gate session. Prefetched when the overlay opens, so
        /// by the time anyone picks a profile the shared half is already in hand and
        /// opening a form costs one request instead of five.
        fetchSharedFormData: function (apiClient, masterState) {
            if (this._sharedForm) return this._sharedForm;

            const headers = this.getAuthHeaders(masterState.token);
            this._sharedForm = Promise.all([
                // 1.1.13: a refusal is a failure, not the list (a locked main session answers 403
                // with a sentence, which broke Edit Profile once it was cached as the libraries).
                fetch(apiClient.getUrl('plugins/homestead/libraries'), { headers })
                    .then(res => { if (!res.ok) throw new Error('libraries ' + res.status); return res.json(); }),
                this.fetchLibraryTags(apiClient, masterState.token, masterState.masterUserId),
                this.fetchAvatarLibrary(apiClient, masterState.token),
                // The server country's own rating system. Never fails the form: null falls
                // back to the US list in renderRatingSelect.
                fetch(apiClient.getUrl('plugins/homestead/ratings'), { headers })
                    .then(res => res.ok ? res.json() : null)
                    .catch(() => null)
            ]).then(([libraries, libraryTags, avatarLibrary, ratings]) => ({
                libraries, libraryTags, avatarLibrary, ratings
            })).catch(err => {
                // Never cache a failure. A server that was briefly unreachable would
                // otherwise keep every form broken until the overlay was closed.
                this._sharedForm = null;
                throw err;
            });

            return this._sharedForm;
        },

        /// The main account's own age limit (MaxParentalRating), for the create form's
        /// choices: a number, null for none, or undefined when it couldn't be
        /// read, which offers every limit and leaves the clamping to the server as before.
        fetchMainLimit: function (apiClient, masterState) {
            return fetch(apiClient.getUrl(`Users/${masterState.masterUserId}`), { headers: this.getAuthHeaders(masterState.token) })
                .then(res => (res.ok ? res.json() : null))
                .then(user => {
                    const policy = user && (user.Policy || user.policy);
                    if (!policy) return undefined;
                    const limit = policy.MaxParentalRating !== undefined ? policy.MaxParentalRating : policy.maxParentalRating;
                    return typeof limit === 'number' ? limit : (limit === null || limit === undefined ? null : undefined);
                })
                .catch(() => undefined);
        },

        /// Dropped when the overlay closes, so reopening the gate always re-reads the
        /// server. Within one session the data does not change underneath us.
        clearSharedFormData: function () {
            this._sharedForm = null;
        },

        fetchLibraryTags: function (apiClient, token, userId) {
            let url;
            try {
                url = apiClient.getUrl('Items/Filters2', { userId: userId, recursive: true });
            } catch (e) {
                return Promise.resolve([]);
            }
            return fetch(url, { headers: this.getAuthHeaders(token) })
                .then(res => res.ok ? res.json() : null)
                .then(data => {
                    const tags = (data && (data.Tags || data.tags)) || [];
                    return Array.from(new Set(tags.filter(tag => tag)))
                        .sort((a, b) => a.localeCompare(b));
                })
                .catch(() => []);
        },

        renderTagSuggestions: function (id, tags) {
            return `<datalist id="${id}">${(tags || []).map(tag => `<option value="${escapeHtml(tag)}"></option>`).join('')}</datalist>`;
        },

        renderTagChip: function (tag) {
            const safe = escapeHtml(tag);
            return `<span class="tag-chip" data-tag="${safe}"><span>${safe}</span><button type="button" class="tag-chip-remove" tabindex="0" aria-label="${t('profileForm.removeTagAria', { tag: safe })}">×</button></span>`;
        },

        renderTagEditor: function (id, tags, placeholder, suggestionsId) {
            const chips = (tags || []).map(tag => this.renderTagChip(tag)).join('');
            return `
                <div class="tag-editor" id="${id}">
                    <div class="tag-chip-list" data-empty-label="${escapeHtml(t('profileForm.noTags'))}" ${(tags || []).length ? '' : 'data-empty="true"'}>${chips}</div>
                    <div class="tag-input-row">
                        <input type="text" class="tag-input" placeholder="${escapeHtml(placeholder)}" list="${suggestionsId}" autocomplete="off" />
                        <button type="button" class="profiles-btn btn-secondary tag-add-btn">${t('common.add')}</button>
                    </div>
                </div>
            `;
        },

        /// The maximum-rating select, shared by both profile forms.
        ///
        /// The five options and their numeric values were written out twice; a rating
        /// added to one copy would silently not exist in the other. Only the id prefix
        /// and which option is preselected differ.
        ///
        /// `maxRating` is compared with ===, so it must already be a number or null.
        /// Passing the raw string from a form control would preselect nothing and
        /// quietly reset the profile's rating on the next save.
        /// `ratings` is the server's plugins/homestead/ratings answer. With it, the
        /// options are that country's ratings and nothing else; without it — an older
        /// server, a failed request — they are the four US ones this form always had.
        ///
        /// `choose` is the create form's (1.1.17): { mainLimit }. Nothing is
        /// preselected; the first option is a disabled "Choose…" and Create asks for a
        /// limit. Only what the main account may give is offered: nothing above its own
        /// limit, and "No Restrictions" only when it has none (the server clamps to it
        /// anyway). With a single option left, that one is shown as chosen.
        renderRatingSelect: function (mode, maxRating, ratings, choose) {
            const id = mode + '-rating-select';
            const country = ratingChoicesFrom(ratings);
            // [value, text]. Country labels are official codes (12A, FSK 16, 14A) and are
            // shown as they are in every language; only the age around them is translated.
            const choices = [['', t('profileForm.noRestrictions')]].concat(country.length
                ? country.map(([score, labels]) => [String(score), t('profileForm.ratingAge', { labels: escapeHtml(labels), score: score })])
                : [
                    ['6', t('profileForm.ratingG')],
                    ['10', t('profileForm.ratingPG')],
                    ['14', t('profileForm.ratingPG13')],
                    ['17', t('profileForm.ratingR')]
                ]);
            // A limit set in Dashboard -> Users is any score, not necessarily one offered
            // here. With no option to preselect, the select fell back to "No Restrictions"
            // and the next save cleared the limit, whatever the save was for. It gets an
            // option of its own.
            const unlisted = typeof maxRating === 'number'
                && !choices.some(([value]) => value !== '' && Number(value) === maxRating);
            if (unlisted) choices.push([String(maxRating), t('profileForm.ratingCurrent', { score: maxRating })]);
            let offered = choices;
            let placeholder = '';
            if (choose) {
                const limit = choose.mainLimit;
                if (typeof limit === 'number') {
                    offered = choices.filter(([value]) => value !== '' && Number(value) <= limit);
                    // The main account's own level is always a choice, between two listed
                    // ages or below them all, as the server's clamp made it before 1.1.17
                    //. "Up to age N", as the apps say it.
                    if (!offered.some(([value]) => Number(value) === limit)) {
                        offered.push([String(limit), t('profileForm.ratingUpToAge', { score: limit })]);
                    }
                }
                if (offered.length > 1) {
                    placeholder = `<option value="choose" disabled selected>${t('profileForm.choose')}</option>\n                            `;
                }
            }
            const opts = placeholder + offered.map(([value, text]) => {
                const current = choose ? offered.length === 1
                    : value === '' ? maxRating === null || maxRating === undefined
                    : maxRating === Number(value);
                return `<option value="${value}" ${current ? 'selected' : ''}>${text}</option>`;
            }).join('\n                            ');

            return `
                <div class="form-group">
                    <label for="${id}">${t('profileForm.maximumRating')}</label>
                    <select id="${id}">
                            ${opts}
                    </select>
                </div>
            `;
        },

        /// Blocked and allowed tag editors, shared by both profile forms.
        ///
        /// Only the id prefix and the starting tags differ: a new profile begins with
        /// none, an existing one with whatever it has. The allowed-tags hint carries
        /// form-hint-warn because an allow-list is subtractive — naming one tag hides
        /// everything without it — and that warning existing in only one of two copies
        /// is exactly the drift this merge is for.
        renderTagSection: function (mode, libraryTags, profile) {
            const p = mode + '-';
            const suggestions = p + 'tag-suggestions';
            const blocked = (profile && profile.blockedTags) || [];
            const allowed = (profile && profile.allowedTags) || [];

            return `
                ${this.renderTagSuggestions(suggestions, libraryTags)}
                <div class="form-group">
                    <label>${t('profileForm.blockedTags')}</label>
                    ${this.renderTagEditor(p + 'blocked-tags', blocked, t('profileForm.tagPlaceholderAdults'), suggestions)}
                    <div class="form-hint">${t('profileForm.blockedTagsHint')}</div>
                </div>
                <div class="form-group">
                    <label>${t('profileForm.allowedTags')}</label>
                    ${this.renderTagEditor(p + 'allowed-tags', allowed, t('profileForm.tagPlaceholderKids'), suggestions)}
                    <div class="form-hint form-hint-warn">${t('profileForm.allowedTagsHint')}</div>
                </div>
            `;
        },

        initTagEditors: function (container) {
            container.querySelectorAll('.tag-editor').forEach(editor => {
                if (editor._tagInit) return;
                editor._tagInit = true;

                const chipList = editor.querySelector('.tag-chip-list');
                const input = editor.querySelector('.tag-input');
                const addBtn = editor.querySelector('.tag-add-btn');
                if (!chipList || !input || !addBtn) return;

                const syncEmpty = () => {
                    if (chipList.querySelector('.tag-chip')) {
                        chipList.removeAttribute('data-empty');
                    } else {
                        // Set here too: a list that starts non-empty carries no label, and
                        // removing its last chip would otherwise show an empty grey box.
                        chipList.setAttribute('data-empty-label', t('profileForm.noTags'));
                        chipList.setAttribute('data-empty', 'true');
                    }
                };

                const addTag = () => {
                    const value = (input.value || '').trim();
                    input.value = '';
                    if (!value) return;
                    const exists = Array.from(chipList.querySelectorAll('.tag-chip')).some(
                        chip => (chip.getAttribute('data-tag') || '').toLowerCase() === value.toLowerCase());
                    if (!exists) {
                        chipList.insertAdjacentHTML('beforeend', this.renderTagChip(value));
                        syncEmpty();
                    }
                };

                addBtn.addEventListener('click', (e) => { e.preventDefault(); addTag(); input.focus(); });
                input.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter') { e.preventDefault(); addTag(); }
                });
                // Committing on blur means a typed-but-not-added tag isn't silently lost on save.
                input.addEventListener('blur', () => addTag());

                chipList.addEventListener('click', (e) => {
                    const removeBtn = e.target.closest('.tag-chip-remove');
                    if (!removeBtn) return;
                    e.preventDefault();
                    removeBtn.closest('.tag-chip').remove();
                    syncEmpty();
                });
                chipList.addEventListener('keydown', (e) => {
                    if (e.key !== 'Enter' && e.key !== ' ') return;
                    const removeBtn = e.target.closest('.tag-chip-remove');
                    if (!removeBtn) return;
                    e.preventDefault();
                    removeBtn.closest('.tag-chip').remove();
                    syncEmpty();
                });
            });
        },

        getTagEditorValues: function (container, id) {
            const editor = container.querySelector('#' + id);
            if (!editor) return [];
            return Array.from(editor.querySelectorAll('.tag-chip'))
                .map(chip => chip.getAttribute('data-tag'))
                .filter(tag => tag);
        },

        /// Runs one startup step, and refuses to let it take the rest of init() with it.
        ///
        /// 1.5.2 shipped a stray backtick inside the stylesheet template literal in
        /// injectStyles. The file still parsed — it was valid JavaScript, just not what
        /// anyone meant — so the syntax check passed and it went out. At runtime
        /// injectStyles threw, and because init() called these bare, the nine steps after
        /// it never ran: no focus trap, so a remote could not reach the gate; no switcher
        /// preferences; no panic shortcut, which is the escape hatch for exactly this;
        /// no session validation. bindEvents had already run, so the route poll kept
        /// raising an unstyled gate and the plugin looked alive while almost nothing
        /// worked. A broken stylesheet should cost styling and nothing else.
        _step: function (name, fn) {
            try {
                fn();
            } catch (e) {
                console.error('Homestead: startup step "' + name + '" failed.', e);
            }
        },

        /// Upstream's TV test, copied so the two cannot disagree.
        ///
        /// From jellyfin-web src/scripts/browser.js isTv(), which is the function behind
        /// browser.tv and therefore behind layoutManager's own auto-detection. Its own
        /// first comment is "This is going to be really difficult to get right", which is
        /// why this is a copy rather than something reasoned out afresh.
        ///
        /// `web0s` is spelt with a ZERO. That is upstream's spelling because it is what
        /// LG actually puts in the user agent, and writing the letter O here would miss
        /// every webOS set silently.
        _uaLooksLikeTv: function (ua) {
            const s = String(ua || '').toLowerCase();
            // The Oculus browser carries samsungbrowser in its UA and is a headset.
            if (s.indexOf('oculusbrowser') !== -1) return false;
            return s.indexOf('tv') !== -1
                || s.indexOf('samsungbrowser') !== -1
                || s.indexOf('viera') !== -1
                || s.indexOf('titanos') !== -1
                || s.indexOf('netcast') !== -1
                || s.indexOf('web0s') !== -1;
        },

        /// Does this browser lay out flex containers with `gap`?
        ///
        /// Chrome 84. webOS 5 (the LG CX) is Chromium 68 and Tizen 6.0 is 76, so on both
        /// of the televisions this plugin has open issues from, every `gap` on a flex
        /// container is ignored and the spacing between children is simply gone.
        ///
        /// Measured, not asked. `@supports (gap: 1px)` answers TRUE on Chromium 68,
        /// because grid gap shipped in 66 and the query cannot tell the two layout modes
        /// apart — so the obvious feature query returns yes on exactly the devices where
        /// flex gap does nothing. Two empty children in a column box with a 1px row-gap
        /// make the box 1px tall where it works and 0 where it does not.
        _supportsFlexGap: function () {
            if (this._flexGapOk !== undefined) return this._flexGapOk;
            if (!document.body) return true;   // too early to tell; assume modern
            let probe;
            try {
                probe = document.createElement('div');
                probe.style.cssText = 'display:flex;flex-direction:column;row-gap:1px;'
                    + 'position:absolute;visibility:hidden;pointer-events:none';
                probe.appendChild(document.createElement('div'));
                probe.appendChild(document.createElement('div'));
                document.body.appendChild(probe);
                this._flexGapOk = probe.scrollHeight === 1;
            } catch (e) {
                this._flexGapOk = true;
            } finally {
                if (probe && probe.parentNode) probe.parentNode.removeChild(probe);
            }
            return this._flexGapOk;
        },

        /// Puts `jpf-tv` and `jpf-no-flex-gap` on <html>, so the stylesheet can size for
        /// a screen three metres away and can replace flex gaps the device ignores.
        ///
        /// The plan said to read `layoutManager.tv`. It cannot be read: layoutManager is
        /// an ES module default export in jellyfin-web and is never placed on window.
        /// What it does do is write `layout-tv` / `layout-mobile` / `layout-desktop` onto
        /// document.documentElement (src/components/layoutManager.js, setLayout), so that
        /// class is the supported signal — and it is strictly better than sniffing,
        /// because it also honours a layout the user has forced in Display settings. A
        /// desktop set to TV mode gets TV sizing, which sniffing would never give it.
        ///
        /// The UA is only the fallback, for the two moments the class is not there yet:
        /// a cold load where we run before layoutManager.init(), and the pre-sign-in gate.
        ///
        /// Re-run on class changes rather than on a timer. layoutManager can switch mode
        /// at runtime and fires 'modechange', but that event is on the module object we
        /// cannot reach; the class attribute it writes is observable, costs nothing when
        /// nothing changes, and is not the route poll's business.
        applyDeviceClasses: function () {
            const root = document.documentElement;
            if (!root) return;

            // Writes only on an actual change. The observer below watches the very
            // attribute this touches, and a write that changes nothing would still be a
            // mutation record and a second pass through here on every unrelated class
            // change Jellyfin makes.
            const apply = () => {
                const isTv = root.classList.contains('layout-tv')
                    || (!root.classList.contains('layout-mobile')
                        && !root.classList.contains('layout-desktop')
                        && this._uaLooksLikeTv(navigator.userAgent));
                if (isTv !== root.classList.contains('jpf-tv')) {
                    root.classList.toggle('jpf-tv', isTv);
                }
            };

            apply();
            root.classList.toggle('jpf-no-flex-gap', !this._supportsFlexGap());

            if (this._deviceClassObserver || typeof MutationObserver === 'undefined') return;
            this._deviceClassObserver = new MutationObserver(() => apply());
            this._deviceClassObserver.observe(root, {
                attributes: true,
                attributeFilter: ['class'],
            });
        },

        /// Drops Homestead's browser caches written by another build (STORAGE_VERSION). The
        /// kept main session, the household's id and the profile in use are kept, so nobody is
        /// signed out by an upgrade.
        migrateStorage: function () {
            try {
                if (localStorage.getItem(STORAGE_VERSION_KEY) === STORAGE_VERSION) return false;
                STORAGE_CACHES.forEach(k => localStorage.removeItem(k));
                try { SESSION_CACHES.forEach(k => sessionStorage.removeItem(k)); } catch (e) { /* no session storage */ }
                localStorage.setItem(STORAGE_VERSION_KEY, STORAGE_VERSION);
                return true;
            } catch (e) {
                return false;
            }
        },

        init: function () {
            this.migrateStorage();
            if (typeof ApiClient === 'undefined') {
                // If ApiClient is not defined yet, wait for it
                setTimeout(() => this.init(), 100);
                return;
            }
            // viewshow fires when Jellyfin's React view system finishes rendering a view.
            // We gate _revealPage() on this event so we never fade in to a blank shell.
            this._viewShowFired = false;
            this._pendingReveal = false;
            // Kicked off now so it usually finishes before anyone actually needs a
            // translated string — fetchAndRenderProfiles awaits it just before drawing
            // the gate for the first time, which is the only render early enough to
            // matter.
            this._step('loadLocale', () => { this._i18nReady = loadLocale(); });
            // fetchAndRenderProfiles awaits this before the first gate render, so it has to
            // be a promise even if the step above failed.
            if (!this._i18nReady) this._i18nReady = Promise.resolve();
            // Follows Jellyfin's Display language when it changes without a reload. Screens
            // drawn after that are in the new language; one already open keeps its text.
            this._step('watchJellyfinLanguage', () => watchJellyfinLanguage(() => {
                this._i18nReady = loadLocale();
            }));

            this._step('bindEvents', () => this.bindEvents());
            this._step('_bindAwayCheck', () => this._bindAwayCheck());
            // Before injectStyles, so the sheet's .jpf-tv and .jpf-no-flex-gap rules match
            // on the first paint rather than after a reflow the viewer can see.
            this._step('applyDeviceClasses', () => this.applyDeviceClasses());
            this._step('injectStyles', () => this.injectStyles());
            // Same reason: the first frame of the gate should already wear the look that
            // matches Jellyfin's theme. Right after the sheet, in the same task, so no frame
            // shows the sheet's own defaults.
            this._step('applyLook', () => this.applyLook());
            // Before anything that can decide about the gate, so every one of those
            // decisions knows whether a cover is waiting on it.
            this._step('_adoptCover', () => this._adoptCover());
            // Kicked off before the first route check so the gate decision is usually made
            // with the real answer in hand rather than the cached one.
            this._step('_dropOldTileArt', () => this._dropOldTileArt());
            this._step('loadSwitcherPrefs', () => this.loadSwitcherPrefs());
            this._step('bindPanicShortcut', () => this.bindPanicShortcut());
            // Bound once for the life of the page. It resolves the active Homestead screen on
            // every event and does nothing when there is none, so it covers the gate, the
            // PIN prompt, the profile forms and every dialog without per-screen wiring.
            this._step('_bindOverlayFocusTrap', () => this._bindOverlayFocusTrap());
            // Before validateSessionState, which can trigger a reload of its own.
            this._step('checkPersistedPanic', () => this.checkPersistedPanic());
            if (this._panicDisabled) return;
            this._step('validateSessionState', () => this.validateSessionState());
            // If the user refreshes while a profile is active, restart the inactivity timer
            setTimeout(() => this._step('initLockoutTimer', () => this.initLockoutTimer()), 800);
        },

        bindEvents: function () {
            // 1.1.3: a request cut off by the page going isn't the server's answer.
            try {
                window.addEventListener('pagehide', () => { this._pageLeaving = true; });
                window.addEventListener('beforeunload', () => { this._pageLeaving = true; });
            } catch (e) { /* no window events */ }
            const doCheck = () => this.checkRoute();

            // Jellyfin view-system events (fires on every page/view change)
            // Use doCheck so all logic is centralised in checkRoute.
            document.addEventListener('viewshow', () => {
                // Mark the view as ready so _revealPage() knows content is rendered.
                this._viewShowFired = true;
                // If _revealPage() was deferred waiting for this event, run it now.
                if (this._pendingReveal) this._revealPage();
                // A page has just been drawn: Homestead's own parts go onto it now, even when
                // the route changed long ago (a reload spends the window before the page
                // exists).
                this._homesteadHash = null;
                doCheck();
            });

            this._bindSettingsRefresh();

            // SPA navigation events
            window.addEventListener('popstate', doCheck);
            window.addEventListener('hashchange', doCheck);

            // Intercept history.pushState / replaceState (React-router style navigation)
            ['pushState', 'replaceState'].forEach(method => {
                const orig = history[method];
                history[method] = function (...args) {
                    orig.apply(history, args);
                    // Small delay so the URL is committed before we read it
                    setTimeout(doCheck, 0);
                };
            });

            // Clear the cached master token on native Jellyfin sign-out, so it does not
            // persist in localStorage on a shared or public device. Signing out of
            // Jellyfin has to mean signing out of Homestead too, or the next person at the
            // machine inherits the switcher.
            document.addEventListener('usersignedout', () => {
                try {
                    localStorage.removeItem(this.config.masterStorageKey);
                    localStorage.removeItem(this.config.activeSessionKey);
                    localStorage.removeItem(this.config.switcherModeKey);
                    this._switcherPrefs = null;
                    // Learned from the same response as the preferences, so it goes with them.
                    this._panicLinkAvailable = null;
                    // deviceGateKey is deliberately NOT removed: it is a property of this
                    // machine, and a TV that signs out occasionally should not quietly
                    // rejoin the household answer it was told to ignore. It is safe to
                    // leave because every entry is filed under an account id and a read
                    // only accepts one belonging to whoever is signed in now — the next
                    // person at this machine gets their own answer, not this one's. The
                    // in-memory copy still has to go, or it would outlive the account.
                    this._deviceGateLoaded = false;
                    this._deviceGate = null;
                    this.clearProfileSession();
                } catch (e) { /* ignore storage errors */ }
            });

            // 500 ms is sufficient because viewshow, popstate and hashchange already cover
            // every SPA navigation. The poll is only a safety net for the cases that change
            // the DOM without changing the route — the video OSD is the one that matters.
            //
            // It backs off to 2 s once playback starts. There is nothing for the plugin to
            // do during playback — the gate is not raised, the bubble is hidden, and the
            // menus are not on screen — and that is exactly when the device has least
            // headroom: a TV decoding 4K is the weakest hardware in the house doing the
            // hardest thing it ever does. Four times fewer wake-ups for work that has no
            // effect.
            //
            // Not stopped outright. The tick is also what notices playback *ending* on a
            // client whose URL does not change, and a poll that switched itself off would
            // then need something else to switch it back on. 2 s is a quarter of a second
            // of latency on the bubble reappearing, which nobody can see.
            this._tickMs = 500;
            const arm = () => {
                clearInterval(this._routeTimer);
                this._routeTimer = setInterval(() => {
                    doCheck();
                    // _lastRouteType is set by checkRoute, so this reads the classification
                    // that has just been made rather than repeating the work to get it.
                    const want = this._lastRouteType === 'videoosd' ? 2000 : 500;
                    if (want !== this._tickMs) {
                        this._tickMs = want;
                        arm();
                    }
                }, this._tickMs);
            };
            arm();

            // Initial check on load
            setTimeout(doCheck, 200);
        },

        /// True when the browser is sitting on the home screen.
        ///
        /// Extracted from checkRoute so reloadAtHome() can ask the same question. The two
        /// must agree: reloadAtHome only redirects when this is false, so a route this
        /// says is home is a route it will never try to build a URL for.
        /// 1.1.10: the route's exact name, '' for none: from the path on a
        /// path-routed build (/web/<name>), else from the fragment (#/<name> or #!/<name>), without
        /// its query and without '.html'. Pages were told apart by substrings before, so
        /// '#/home.html?plugin=1' counted as a plugin page and skipped Who's Watching.
        _routeName: function () {
            const hash = (window.location && window.location.hash) || '';
            const pathname = (window.location && window.location.pathname) || '';
            const clean = r => String(r || '').split(/[?#]/)[0].replace(/\/+$/, '').replace(/^\/+/, '').replace(/\.html$/i, '').toLowerCase();
            const webRoute = pathname.match(/^.*\/web\/(.*)$/);
            const fromPath = webRoute ? clean(webRoute[1]) : '';
            if (fromPath && fromPath !== 'index') return fromPath;
            const m = hash.match(/^#!?\/?(.*)$/);
            return m ? clean(m[1]) : '';
        },

        /// The routes Who's Watching and the away check leave alone (1.1.10): signing in and
        /// choosing a server, matched by exact name. Every other route is gated.
        GATE_EXEMPT_ROUTES: ['login', 'selectserver', 'addserver', 'forgotpassword', 'forgotpasswordpin'],
        /// 1.1.12: Jellyfin's sign-in and server-selection pages, by exact name. A search or an
        /// address that merely contained "login" or "selectserver" used to count, and signed the
        /// household out on reload.
        _isSignInRoute: function () {
            const name = this._routeName();
            return name === 'login' || name === 'selectserver';
        },

        _isGateExemptRoute: function () {
            const name = this._routeName();
            return this.GATE_EXEMPT_ROUTES.indexOf(name) !== -1 || /^wizard/.test(name);
        },

        isHomeRoute: function () {
            // 1.1.10: by the route's exact name. Before, any hash or path containing
            // "configuration", "plugin", "login" or "selectserver" was not home, so a query
            // naming one of them skipped Who's Watching.
            const name = this._routeName();
            return name === '' || name === 'home';
        },

        /// The home screen's URL in whichever routing style this build of jellyfin-web
        /// uses, or null when neither shape is recognisable.
        ///
        /// Two styles are in the wild: 10.10 and earlier keep the route in the fragment
        /// ('/web/index.html#/home.html'), 10.11 moved it into the path ('/web/home').
        /// Guessing wrong here means a 404 rather than a stale page, so an unrecognised
        /// shape returns null and the caller stays put instead.
        homeUrl: function () {
            const loc = window.location;
            const hash = loc.hash || '';
            // 1.1.10: a path starting '//' would make the address
            // protocol-relative (another host); one leading slash is kept.
            const pathname = String(loc.pathname || '').replace(/^\/{2,}/, '/');

            // Hash-routed: the document does not change, only the fragment. Whichever
            // prefix this build uses is reused rather than guessed at.
            if (hash.startsWith('#!/')) return pathname + loc.search + '#!/home.html';
            if (hash.startsWith('#/')) return pathname + loc.search + '#/home.html';

            // Path-routed: '/web/mypreferencesmenu' -> '/web/home'. Matched from '/web/'
            // so a server hosted on a base path keeps it.
            const m = pathname.match(/^(.*\/web\/)/);
            if (m) return m[1] + 'home';

            return null;
        },

        /// Reloads onto the home screen. For every caller here the signed-in identity has
        /// just changed, so the app must re-initialise under the new token — and the page
        /// that was on screen belonged to the previous profile.
        ///
        /// Issue #22: this used to be a bare reload, which preserves the route. Switching
        /// from the user menu therefore reloaded /web/mypreferencesmenu as the new
        /// profile, leaving the user to find their own way home. The gate never showed it
        /// because the gate only ever runs from home, where the two are the same thing.
        reloadAtHome: function () {
            // Already home: reload exactly as before. This is the path the gate uses and
            // the one with hardware testing behind it, so it is left untouched. It also
            // keeps homeUrl() away from the one case it could get wrong — a hash-routed
            // build sitting at '/web/' with no fragment, where the path branch would
            // wrongly produce '/web/home'.
            if (this.isHomeRoute()) {
                this._reloadWithFallback(null);
                return;
            }

            this._reloadWithFallback(this.homeUrl());
        },

        /// How long to wait before deciding a navigation attempt did not take.
        ///
        /// Long enough that a slow television is not interrupted mid-teardown, short
        /// enough that somebody who tapped a profile is not left staring at the wrong
        /// account. A page that is genuinely unloading never reaches the timer.
        RELOAD_ESCALATE_MS: 1200,

        /// Reloads the page, and checks that the reload happened.
        ///
        /// By the time this runs the switch is complete everywhere except the screen: the
        /// profile's token is in localStorage and in ApiClient, and all that is left is for
        /// the document to be rebuilt under the new identity. If that does not happen,
        /// jellyfin-web goes on rendering the page it built for the *previous* profile —
        /// its home sections, its Continue Watching, its Next Up — while the header shows
        /// the profile that was picked, because Homestead draws that part itself.
        ///
        /// Reported on Samsung Tizen as "it lets you pick a profile, but nothing changes
        /// once you load in". The credentials, the token and the server were all ruled out
        /// first; what was left is that `location.reload()` is not reliable everywhere this
        /// runs. The bundled television clients serve jellyfin-web from a local file://
        /// origin, which is where it has been seen to do nothing at all.
        ///
        /// So each step is a different mechanism rather than a retry of the same one. The
        /// last rung says so out loud: showing a child the parent's Continue Watching while
        /// they believe it is theirs is worse than admitting the reload failed.
        _reloadWithFallback: function (target) {
            const step = (n) => {
                try {
                    if (n === 0) {
                        if (target) {
                            // replace() rather than assignment so Back does not return to
                            // the previous profile's page.
                            window.location.replace(target);
                            // A fragment-only change does not reload the document, and a
                            // full re-initialisation is the entire point of the call.
                            if (target.indexOf('#') !== -1) window.location.reload();
                        } else {
                            window.location.reload();
                        }
                    } else if (n === 1) {
                        // Assignment, not replace(): a different code path in the browser,
                        // which is the only reason to try it at all.
                        window.location.href = target || window.location.href;
                    } else if (n === 2) {
                        // Force a cache-busting navigation. Some webviews treat a reload
                        // of an identical URL as a no-op but will honour a changed query.
                        const url = target || window.location.href;
                        const sep = url.indexOf('?') === -1 ? '?' : '&';
                        const bust = url.indexOf('#') === -1
                            ? url + sep + 'jpf=' + Date.now()
                            : url.replace('#', sep + 'jpf=' + Date.now() + '#');
                        window.location.href = bust;
                    } else {
                        this._reloadFailed();
                        return;
                    }
                } catch (e) {
                    // A blocked navigation must not stop the ladder.
                }
                this._reloadTimer = setTimeout(() => step(n + 1), this.RELOAD_ESCALATE_MS);
            };

            // A navigation that has committed fires pagehide, and on a set slow enough to
            // still be running timers a step later the escalation would then navigate a
            // second time — onto a cache-busted URL nobody asked for. The ladder is for a
            // reload that does nothing, not for one that is merely slow.
            //
            // Taken off again when the ladder ends, which is not academic: the last rung
            // reveals the page and leaves the viewer able to try another profile, so a
            // ladder that never unbinds leaves a pair of listeners behind per attempt.
            this._releaseReloadGuards();
            const stop = () => { if (this._reloadTimer) clearTimeout(this._reloadTimer); };
            this._reloadGuards = stop;
            window.addEventListener('pagehide', stop);
            window.addEventListener('beforeunload', stop);

            step(0);
        },

        /// Nothing rebuilt the page, so the profile that was chosen is signed in but the
        /// screen still belongs to whoever was there before. Reveal the page and say so —
        /// the alternative is leaving somebody looking at another person's library and
        /// believing it is their own.
        /// Drops the pagehide/beforeunload pair the ladder arms. Safe with none outstanding.
        _releaseReloadGuards: function () {
            if (!this._reloadGuards) return;
            window.removeEventListener('pagehide', this._reloadGuards);
            window.removeEventListener('beforeunload', this._reloadGuards);
            this._reloadGuards = null;
        },

        _reloadFailed: function () {
            this._reloading = false;
            this._releaseReloadGuards();
            try { localStorage.removeItem(this.config.switchingKey); } catch (e) { /* ignore */ }

            // The switch hid the page behind an opaque overlay, or behind the head
            // script's opacity:0. Either would leave this message invisible.
            document.documentElement.style.removeProperty('opacity');
            document.documentElement.style.removeProperty('background');
            this._dropCover();
            const overlay = document.getElementById('profiles-gate-overlay');
            if (overlay) overlay.remove();

            console.error('Homestead: the page could not be reloaded after switching.');
            this.showAlert(t('switcher.reloadFailedTitle'), t('switcher.reloadFailedBody'));
        },

        /// Jellyfin signs one account out and another in without reloading the page, and its
        /// sign-out event isn't a DOM event in 12.4 (the 'usersignedout' listener never runs).
        /// So the account is looked at on every route check (one call, no storage), and when it
        /// changes everything Homestead learnt in memory for the last one is dropped: its
        /// switcher preferences (an administrator's "no Who's Watching" kept the next main
        /// account from getting it: live, 8 Dec), the administrator decisions, the account read
        /// for the pages, the household mark, the first-use and managed state.
        _noteSignedInUser: function () {
            let id = '';
            try { id = (typeof ApiClient !== 'undefined' && ApiClient && ApiClient.getCurrentUserId) ? this.normalizeGuid(ApiClient.getCurrentUserId() || '') : ''; } catch (e) { return; }
            if (id === this._lastSignedInUser) return;
            const before = this._lastSignedInUser;
            this._lastSignedInUser = id;
            if (before === undefined) return;
            this._switcherPrefs = null;
            this._switcherPrefsLoading = false;
            this._panicLinkAvailable = null;
            this._deviceGateLoaded = false;
            this._deviceGate = null;
            this._adminOutsideFor = null;
            this._adminCheckedFor = null;
            this._homesteadAccountFor = null;
            this._homesteadAccount = null;
            this._homesteadHash = null;
            this._householdMarkFor = null;
            this._firstAvatarFor = null;
            this._managedRaw = undefined;
            this._managedBarFor = null;
            this._ownListingFor = null;
        },

        checkRoute: function () {
            // Emergency disable: do nothing at all. This runs on a 500 ms timer, so without
            // this guard it would rebuild the gate immediately after the teardown.
            if (this._panicDisabled) return;

            // 1.1.2.2: another account signed in on this page forgets what was learnt for the
            // last one before anything below decides with it.
            this._noteSignedInUser();
            // 1.1.11: a page loaded in a profile session locks the kept main session (once).
            this._relockOnLoad();

            const hash = window.location.hash || '';
            const path = window.location.pathname || '';

            const isHome = this.isHomeRoute();
            // 1.1.10: Who's Watching on start is asked for on every route but
            // signing in and choosing a server, not only on home: a deep link (details, search,
            // a home URL with a query) skipped it and left the main account in use.
            const gateable = !this._isGateExemptRoute();

            // 1.1.2.3 (live, 8 Dec): a page load that lands anywhere but home asks for the
            // preferences too. They were asked for only from home and from init, which on a
            // reload runs before the client has its token, so a reload on the menu page never
            // learnt that an administrator is outside a household (no "Profiles" note) or
            // that a main account is one (no Homestead section). It settles after one answer
            // per account: _panicLinkAvailable is set by the answer and by its failure, and
            // loadSwitcherPrefs returns at once while asking or before sign-in.
            if (!isHome && this._panicLinkAvailable === null) this.loadSwitcherPrefs();

            // skipReveal: set to true when we know the gate overlay is about to be shown.
            // In that case showProfileOverlay() will call _revealPage() once the overlay
            // covers the page, preventing a blank-home flash during the async profile fetch.
            let skipReveal = false;

            if (isHome) {
                // Preferences are null until we have learned them for this account. Waiting
                // is the safe direction: loadSwitcherPrefs() re-runs this check the moment it
                // resolves, so at worst the gate arrives a beat late — whereas guessing would
                // flash a full-screen overlay at somebody who turned it off, on every load.
                //
                // Usually unknown because init() ran before the user had signed in, so there
                // was no token to ask with. Retrying here is what gets the gate working on the
                // first home screen after a fresh login. loadSwitcherPrefs guards itself and
                // settles on the historical default if the request fails, so this cannot spin
                // on the 500 ms route poll.
                // _panicLinkAvailable rides on the same response and is never cached, so a
                // browser holding a valid preferences cache would otherwise never learn it
                // and would hide the emergency link for the whole session.
                if (this.getSwitcherPrefs() === null || this._panicLinkAvailable === null) {
                    this.loadSwitcherPrefs();
                }

                if (!this._managedReturnDone && !document.getElementById('profiles-gate-overlay') && this._landAfterManaged()) {
                    // 1.1.2.5: back from "Change <name>'s settings": Manage Profiles opens itself.
                    skipReveal = true;
                }
            }
            if (gateable && !skipReveal) {
                if (!isHome && this.getSwitcherPrefs() === null) this.loadSwitcherPrefs();
                if (this.shouldAskOnStartup()
                    && !this.isProfileSessionActive()
                    && !this._switcherOpen
                    && !this._reloading
                    && !document.getElementById('profiles-gate-overlay')) {
                    // (1.1.3: not while Who's Watching is being opened on purpose: its list is
                    // fetched first, so for a moment there is no overlay, and the startup gate
                    // drew itself over the switcher. Done's landing on Edit Profile lost to it.)
                    skipReveal = true;
                    this.interceptHomeAndShowProfiles();
                }
            }
            if (!isHome) {
                // If we navigate away from home, ensure the overlay is removed if it somehow got stuck
                //
                // Not while a switch is reloading the page. executeProfileSwitch marks the
                // new profile active *before* it reloads, which is exactly this test's
                // "stuck" signature — so on any page but home (the switcher opened from the
                // button or the user menu) the next tick took the opaque gate down and showed
                // the old profile's page until the navigation landed. On a television that is
                // most of a second.
                if (!this._reloading && !this._switcherOpen
                    && document.getElementById('profiles-gate-overlay') && this.isProfileSessionActive()) {
                    this.removeProfileOverlay();
                }
            }

            // Monitor and hide shadow profiles from admin user management list
            const isUsersPage = hash.includes('users') || path.includes('users');
            if (isUsersPage) {
                this.monitorAndHideShadowProfiles();
            } else {
                if (this.usersObserver) {
                    this.usersObserver.disconnect();
                    this.usersObserver = null;
                }
                this.isMonitoringUsers = false;
                this.subProfileIdsToHide = null;
            }

            // ── Active player: URL-based detection ──────────────────────────────
            const isActivePlayer = hash.includes('videoosd') ||
                                   hash.includes('/nowplaying') ||
                                   (hash.includes('video') && !hash.includes('videos'));

            // ── Active player: DOM-based detection (catches delayed URL updates) ──
            // The OSD element appears in the DOM the moment playback starts.
            // Class selectors only. This list carried [class*="videoOsd"] and
            // [class*="osdBottom"] as well, and an unqualified attribute-substring
            // selector cannot use the class index — the engine walks every element in the
            // document and tests each one. That ran twice a second, for the life of the
            // page, on every device, including the weakest hardware in the house *during
            // playback*, which is the one moment it has least to spare.
            //
            // They also never matched anything the three explicit names beside them did
            // not already match: .videoOsdBottom is itself the element [class*="videoOsd"]
            // was reaching for. Verified against jellyfin-web 10.11 —
            // src/controllers/playback/video/index.html — and recorded in
            // tests/upstream-selectors.json.
            const hasOsdDom = !!document.querySelector(
                '.videoOsdBottom, .osdControls, .upNextContainer, .btnExitVideo'
            );

            // ── Admin / server-management pages ─────────────────────────────────
            // Exception: our own plugin settings page (configurationpage?name=Homestead) is
            // the only admin-area page where the button should stay visible.
            //
            // Both spellings are accepted. The page was registered as "Profiles" until 1.5
            // and the name is what forms this URL, so a browser sitting on the old address —
            // a bookmark, or a tab open across the upgrade — would otherwise lose the button.
            const isProfilesSettingsPage = hash.includes('configurationpage')
                && (hash.toLowerCase().includes('name=homestead')
                    || hash.toLowerCase().includes('name=profiles'));

            const isDashboard = !isProfilesSettingsPage && (
                hash.includes('dashboard')       || hash.includes('/admin')       ||
                hash.includes('useredit')        || hash.includes('usernew')      ||
                hash.includes('userparentalcontrol') || hash.includes('userlibraryaccess') ||
                hash.includes('userpassword')    || hash.includes('scheduledtasks') ||
                hash.includes('serveractivity')  || hash.includes('installedplugins') ||
                hash.includes('pluginscatalog')  || hash.includes('apikeys')      ||
                hash.includes('devices')         || hash.includes('dlnaprofiles') ||
                hash.includes('dlnasettings')    || hash.includes('networking')   ||
                hash.includes('notificationlist')|| hash.includes('streamingsettings') ||
                hash.includes('playbackconfiguration') ||                           
                hash.includes('library.html')    || hash.includes('librarydisplay') ||
                hash.includes('librarypathmapping') || hash.includes('log.html')  ||
                hash.includes('metadataeditor')  || hash.includes('metadatamanager') ||
                hash.includes('edititemmetadata')|| hash.includes('mediainfo')    ||
                hash.includes('configurationpage')  || // all other plugin config pages
                path.includes('dashboard')       || path.includes('/admin')
            );

            // The sign-in and server-select screens belong to nobody. validateSessionState
            // already forgets the previous account there, but only once, at init — and the
            // iOS app signs out without reloading, so init never runs again and the old
            // account's profile and master carried straight into the next sign-in. Classified
            // here, from the URL this tick already read, so the bubble can act on it without
            // a second look at location. Same four tests validateSessionState uses: the two
            // must agree on what a sign-in screen is.
            const isSignIn = this._isSignInRoute();

            const viewType = isSignIn                        ? 'signin'
                           : (isActivePlayer || hasOsdDom) ? 'videoosd'
                           : isDashboard                   ? 'dashboard'
                           : isHome                        ? 'home'
                                                          : 'other';
            this._lastRouteType = viewType;
            this.evaluateFloatingBubbleVisibility(viewType);
            this._markHouseholdProfile();

            // 1.1.1: the profile button, the menu page, the Profile page and a Restricted
            // profile's settings pages; and the "Change Kids' settings" bar. 1.1.1.1: whatever
            // the page or a browser's stored state holds, a failure here is Homestead's alone
            // and never stops the route check.
            try { this.syncHomesteadPages(hash); } catch (e) { console.error('Homestead: page sync failed.', e); }
            let barUser = '';
            try { barUser = (typeof ApiClient !== 'undefined' && ApiClient && ApiClient.getCurrentUserId) ? String(ApiClient.getCurrentUserId() || '') : ''; } catch (e) { /* no client yet */ }
            // Decided once the client knows who is signed in, then once per route change.
            if (barUser && this._managedBarFor !== hash + '|' + barUser) {
                this._managedBarFor = hash + '|' + barUser;
                try { this.syncManagedBar(); } catch (e) { console.error('Homestead: managed bar failed.', e); }
            }

            // Reveal the page now that the gate decision has been made.
            // Skip when skipReveal is set — the overlay isn't in the DOM yet and
            // revealing now would show a blank page during the profile fetch.
            if (!skipReveal) this._revealPage();

            // The startup cover is waiting on exactly the decision made above. If it was
            // not "raise the gate" — a profile is already active, the preferences say no
            // or are not this account's, this is not home, the sign-in page — there is
            // nothing coming to replace it. A cached boolean first: this runs twice a
            // second for the life of the page, and the cover is up for a second or two of
            // it at most.
            // Off home it comes down even while a gate request is out: that gate is never
            // going to be drawn here.
            if (this._coverUp && !skipReveal && !this._coverForSwitch
                && (!isHome || !this._coverHeldForGate)) this._dropCover();
        },

        // Smoothly fades the page back in after a profile switch.
        // Guards on _viewShowFired to ensure React has rendered the view before we
        // expose it — otherwise a blank white shell flashes for a moment.
        /**
         * Records the colour the page is currently painted in, so the next load can hold
         * that colour while it renders instead of a hardcoded one.
         *
         * The head script used to set background:#101010 and color-scheme:dark
         * unconditionally. Jellyfin ships light themes and lets a user pick any of them,
         * so on every one of those a profile switch flashed a full-screen black rectangle
         * — the exact flash the head script exists to prevent, just in the other
         * direction. It also forced dark form controls and scrollbars for that moment.
         *
         * Read here rather than guessed there, because here is the one place the answer is
         * knowable: the page is fully rendered, the theme stylesheet has applied, and
         * whatever the user is looking at is what we should keep showing.
         *
         * Returns the colour, so the caller can paint with it immediately as well.
         */
        _captureLeavingBackground: function () {
            let colour = '';
            try {
                // The body carries the theme colour in Jellyfin's stylesheets; when it is
                // transparent the colour is on <html> behind it, so ask that instead.
                const fromBody = getComputedStyle(document.body || document.documentElement).backgroundColor;
                colour = this._isSeeThrough(fromBody)
                    ? getComputedStyle(document.documentElement).backgroundColor
                    : fromBody;
            } catch (e) { /* fall through to the default */ }

            if (!colour || this._isSeeThrough(colour)) colour = '#101010';

            // The scheme has to match the colour or the browser paints dark scrollbars and
            // form controls over a light page for the length of the switch.
            const scheme = this._isLightColour(colour) ? 'light' : 'dark';

            try {
                localStorage.setItem(this.config.backgroundKey, colour + '|' + scheme);
            } catch (e) { /* private mode: the head script falls back on its own */ }

            return colour;
        },

        /** True for a colour that is missing or fully transparent. */
        _isSeeThrough: function (colour) {
            if (!colour) return true;
            if (colour === 'transparent') return true;
            const m = /^rgba\(\s*[\d.]+\s*,\s*[\d.]+\s*,\s*[\d.]+\s*,\s*0*\.?0*\s*\)$/.exec(colour);
            return !!m;
        },

        /**
         * Relative luminance, so "which colour-scheme is this" is decided by the colour
         * itself rather than by a list of theme names that would need updating whenever
         * Jellyfin adds one.
         */
        _isLightColour: function (colour) {
            const m = /^rgba?\(\s*([\d.]+)\s*,\s*([\d.]+)\s*,\s*([\d.]+)/.exec(colour);
            if (!m) return false;
            const r = parseFloat(m[1]), g = parseFloat(m[2]), b = parseFloat(m[3]);
            return (0.2126 * r + 0.7152 * g + 0.0722 * b) > 128;
        },

        // ── The startup cover ──────────────────────────────────────────────────────
        //
        // With "Ask on startup" on, the home screen used to be on view before the gate:
        // jellyfin-web renders home as soon as it has a user, while the gate waits for the
        // first route check (200 ms after init, which itself waits for ApiClient), then for
        // the profile list from the server, then fades in from opacity 0 over 220 ms. On a
        // phone that was a third of a second of somebody else's Continue Watching; on a
        // television more. The head script now covers the page before the first frame
        // when the cached preferences say the gate is coming — see WebInjection.HeadScript
        // for the rules it decides by — and everything here is about taking it down again
        // at the right moment:
        //
        //   - the gate is drawn and opaque           -> showProfileOverlay
        //   - the gate is not coming after all       -> checkRoute, interceptHomeAndShowProfiles
        //   - the gate request failed                -> fetchAndRenderProfiles
        //   - the emergency disable, a failed reload -> applyPanicDisable, _reloadFailed
        //   - none of the above within GATE_COVER_MS -> the backstop timer
        //
        // It is a pseudo-element under the gate's z-index, not opacity on <html>, so the
        // gate can be drawn and fade in while the cover is still behind it, and dropping
        // the cover is then invisible because the two are the same colour.

        _coverUp: false,
        _coverHeldForGate: false,
        _coverExtended: false,

        /// The gate's fade-in (#profiles-gate-overlay's `transition: opacity 0.22s`), with
        /// a margin. Change the two together.
        GATE_FADE_MS: 260,

        /// Notes a cover the head script put up, or puts one up when a page that has no
        /// head script — the Tizen package — is heading for the gate. The second case is
        /// late by construction (the package's own page has been showing for a while) but
        /// still takes home off the screen sooner than the gate would.
        _adoptCover: function () {
            const root = document.documentElement;
            if (root.getAttribute('data-jpf-cover') !== null) {
                this._coverUp = true;
                return;
            }
            // Only the head script knows about the reload that is landing; that page has
            // its own cover and no gate.
            if (window.__jpSwitching) return;
            if (!this._gateIsComing()) return;

            if (!document.getElementById('jpf-cover-css')) {
                const style = document.createElement('style');
                style.id = 'jpf-cover-css';
                style.textContent = GATE_COVER_CSS;
                document.head.appendChild(style);
            }
            root.setAttribute('data-jpf-cover', '');
            this._coverUp = true;
            this._armCoverBackstop();
        },

        /// checkRoute's gate decision, asked ahead of time from what is already cached.
        /// Every input unknown or missing reads as no.
        _gateIsComing: function () {
            try {
                if (localStorage.getItem(this.config.panicKey)) return false;
            } catch (e) { return false; }
            if (!this._hasStoredSession()) return false;
            return !this._isGateExemptRoute() && this.shouldAskOnStartup() && !this.isProfileSessionActive();
        },

        /// True when jellyfin-web holds a token for some server. ApiClient's own token is
        /// empty for a moment during startup, so it is not the thing to ask.
        _hasStoredSession: function () {
            try {
                const creds = JSON.parse(localStorage.getItem('jellyfin_credentials') || 'null');
                return !!(creds && Array.isArray(creds.Servers) && creds.Servers.some(s => s && !!s.AccessToken));
            } catch (e) {
                return false;
            }
        },

        _armCoverBackstop: function () {
            try { clearTimeout(window.__jpCoverT); } catch (e) { /* none armed */ }
            window.__jpCoverT = setTimeout(() => this._dropCover(), GATE_COVER_MS);
        },

        /// The gate request is out. The head script's timer started before this script had
        /// even loaded, so it gets one fresh allowance — once, so a gate that never comes
        /// is still bounded.
        _holdCoverForGate: function () {
            if (!this._coverUp) return;
            this._coverHeldForGate = true;
            if (this._coverExtended) return;
            this._coverExtended = true;
            this._armCoverBackstop();
        },

        /// Puts the cover up for a switch that is about to reload the page. No timer: the
        /// reload replaces the document, and _reloadFailed drops it if that never happens.
        _holdCoverForSwitch: function () {
            try {
                if (!document.getElementById('jpf-cover-css')) {
                    const style = document.createElement('style');
                    style.id = 'jpf-cover-css';
                    style.textContent = GATE_COVER_CSS;
                    (document.head || document.documentElement).appendChild(style);
                }
                clearTimeout(window.__jpCoverT);
                window.__jpCoverT = null;
                document.documentElement.setAttribute('data-jpf-cover', '');
                this._coverUp = true;
                this._coverForSwitch = true;
            } catch (e) { /* no document: nothing to cover */ }
        },

        /// Takes the cover down. Safe to call at any time, any number of times, and with
        /// no cover up; it also clears one this object never noticed going up.
        _dropCover: function () {
            this._coverUp = false;
            this._coverForSwitch = false;
            this._coverHeldForGate = false;
            try {
                clearTimeout(window.__jpCoverT);
                window.__jpCoverT = null;
            } catch (e) { /* no timer */ }
            try { document.documentElement.removeAttribute('data-jpf-cover'); } catch (e) { /* no document */ }
        },

        _revealPage: function () {
            if (this._pageRevealed || !document.documentElement.style.opacity) return;

            // Defer until Jellyfin's view system has finished rendering the view.
            // _viewShowFired is set by the viewshow listener in bindEvents().
            if (!this._viewShowFired) {
                this._pendingReveal = true;
                return;
            }

            this._pageRevealed = true;
            this._pendingReveal = false;

            // The reload this flag was raised for has landed. Clearing it here rather than
            // only in removeProfileOverlay() matters twice over: the session mirror is
            // believed only while the flag is up, so leaving it set would keep a marker
            // alive across a genuine app close; and the head script hides the page whenever
            // it sees the flag, so a stale one cost a fade on every later hard refresh.
            //
            // Safe this late: validateSessionState() ran during init() and has already
            // pulled anything it needed into the in-memory tier.
            if (!this._reloading) {
                try { localStorage.removeItem(this.config.switchingKey); } catch (e) { /* ignore */ }
                // The head script has almost certainly already taken the key; this is the
                // copy that actually outlives it.
                try { window.__jpSwitching = 0; } catch (e) { /* ignore */ }
            }

            if (window.__jpReveal) {
                clearTimeout(window.__jpReveal);
                window.__jpReveal = null;
            }

            document.documentElement.style.transition = 'opacity 0.18s ease';
            document.documentElement.style.opacity = '1';
            setTimeout(() => {
                document.documentElement.style.removeProperty('opacity');
                document.documentElement.style.removeProperty('transition');
                document.documentElement.style.removeProperty('background');
                document.documentElement.style.removeProperty('color-scheme');
                this._pageRevealed = false;
            }, 220);
        },

        isMonitoringUsers: false,
        subProfileIdsToHide: null,
        usersObserver: null,

        monitorAndHideShadowProfiles: function () {
            const apiClient = ApiClient;
            if (!apiClient) return;

            // Fetch only once per page visit
            if (this.isMonitoringUsers) {
                this.applyUsersHide();
                return;
            }
            this.isMonitoringUsers = true;

            // 1.1.3: an administrator's route, asked only by an administrator, with
            // its own token. A profile on a page whose address has "users" in it asked with the
            // main account's token, got 401 and logged an error on every route check.
            const token = apiClient.accessToken();
            if (!token) return;
            const user = typeof apiClient.getCurrentUser === 'function'
                ? Promise.resolve(apiClient.getCurrentUser()).catch(() => null)
                : Promise.resolve(null);

            const url = apiClient.getUrl('plugins/homestead/admin/mappings');
            user.then(u => {
                // Not an administrator: nothing to hide, and not asked again on this page.
                if (!u || !u.Policy || u.Policy.IsAdministrator !== true) return null;
                return fetch(url, { headers: this.getAuthHeaders(token) }).then(res => {
                    if (!res.ok) throw new Error("Could not load mappings");
                    return res.json();
                });
            })
            .then(data => {
                if (!data) return;
                const subProfiles = data.SubProfiles || [];
                this.subProfileIdsToHide = subProfiles.map(p => this.normalizeGuid(p.ProfileUserId));
                
                // Start a MutationObserver to hide cards as they are rendered dynamically
                if (this.usersObserver) {
                    this.usersObserver.disconnect();
                }

                this.usersObserver = new MutationObserver(() => this.applyUsersHide());
                this.usersObserver.observe(document.body, { childList: true, subtree: true });
                this.applyUsersHide();
            })
            .catch(err => {
                console.error("Homestead: Error fetching admin mappings for hide logic:", err);
                this.isMonitoringUsers = false;
            });
        },

        applyUsersHide: function () {
            if (!this.subProfileIdsToHide || this.subProfileIdsToHide.length === 0) return;

            // Find all cards, list items, or elements with data-id or containing useredit links
            const cards = document.querySelectorAll('.card, .listItem, [data-id]');
            cards.forEach(card => {
                let id = card.getAttribute('data-id');
                if (id) {
                    id = this.normalizeGuid(id);
                    if (this.subProfileIdsToHide.includes(id)) {
                        card.style.display = 'none';
                        return;
                    }
                }

                // Check for links inside (e.g. useredit.html?userId=...)
                const links = card.querySelectorAll('a');
                for (let i = 0; i < links.length; i++) {
                    const href = links[i].getAttribute('href') || '';
                    if (href.includes('userId=')) {
                        const match = href.match(/userId=([^&]+)/);
                        if (match) {
                            const normalizedId = this.normalizeGuid(match[1]);
                            if (this.subProfileIdsToHide.includes(normalizedId)) {
                                card.style.display = 'none';
                                break;
                            }
                        }
                    }
                }
            });
        },

        // ── Active-profile session storage ────────────────────────────────────────
        // The active profile lives in sessionStorage deliberately: closing the app should
        // drop back to the picker rather than leave a child profile signed in.
        //
        // Some runtimes throw sessionStorage away on a full reload — and a full reload is
        // exactly how a profile switch finishes. The marker is then gone by the time the
        // page comes back, validateSessionState() concludes the app was closed, and it
        // reverts to the master token. On Samsung's Tizen that looked like the avatar
        // changing and nothing else (issues #15 and #16). On Android it is worse, because
        // the revert reloads: the reload loses the marker again, which reverts again — the
        // picker over and over, which is what an Android reporter saw.
        //
        // That was first fixed by sniffing for Tizen, which meant meeting each new runtime
        // through a bug report. There is no sniff any more. The rule is about WHY
        // sessionStorage is empty, which is the part that actually decides the answer:
        //
        //   empty because the app was closed     -> show the picker, drop the profile
        //   empty because our own reload lost it -> put it back, keep the profile
        //
        // and those two are told apart by the switching flag, which is set immediately
        // before every reload this plugin performs and at no other time.
        //
        // Values are also held in memory for the life of the page, so a runtime where
        // sessionStorage does not work at all still behaves while the page lives.
        SESSION_MIRROR_PREFIX: 'jpf-persist-',

        /// How long after our own reload the mirror is still believable. A reload takes
        /// seconds; anything older is a new session wearing a flag nobody cleared.
        SESSION_MIRROR_MAX_AGE_MS: 60000,

        _sessionMemory: {},

        _sessionSet: function (key, value) {
            this._sessionMemory[key] = value;
            try { sessionStorage.setItem(key, value); } catch (e) { /* storage blocked */ }
            try {
                localStorage.setItem(
                    this.SESSION_MIRROR_PREFIX + key,
                    JSON.stringify({ v: value, t: Date.now() }));
            } catch (e) { /* full or blocked — sessionStorage is still the primary */ }
        },

        _sessionGet: function (key) {
            if (Object.prototype.hasOwnProperty.call(this._sessionMemory, key)) {
                return this._sessionMemory[key];
            }

            let value = null;
            try { value = sessionStorage.getItem(key); } catch (e) { /* storage blocked */ }
            if (value !== null) {
                this._sessionMemory[key] = value;
                return value;
            }

            const mirrored = this._readSessionMirror(key);
            if (mirrored === null) return null;

            // Put it back where the rest of the code expects to find it, so this costs one
            // read per page load rather than one per call.
            this._sessionMemory[key] = mirrored;
            try { sessionStorage.setItem(key, mirrored); } catch (e) { /* storage blocked */ }
            return mirrored;
        },

        /// The mirrored value, but only when this page load is the continuation of a reload
        /// we caused, and that reload was recent. Null otherwise — which is what still makes
        /// closing the app drop back to the picker.
        _readSessionMirror: function (key) {
            // The injected head script consumes this key: it runs synchronously during head
            // parsing, while profiles.js is deferred, so by the time anything here looks the
            // key has been gone for the whole document parse. Reading localStorage alone made
            // this function return null every single time, which left the 1.4.6 switch-loop
            // fix dead on arrival — the three-reload backstop was doing all the work.
            //
            // The head script republishes it as a window global for this reason. localStorage
            // stays as the fallback for a page still carrying an older head script, and for
            // any caller reached before the head script has run.
            let switching = false;
            try { switching = !!window.__jpSwitching; } catch (e) { /* no window */ }
            if (!switching) {
                try {
                    switching = !!localStorage.getItem(this.config.switchingKey);
                } catch (e) { return null; }
            }
            if (!switching) return null;

            let raw = null;
            try { raw = localStorage.getItem(this.SESSION_MIRROR_PREFIX + key); } catch (e) { return null; }
            if (raw === null) return null;

            let parsed = null;
            try { parsed = JSON.parse(raw); } catch (e) { /* the older mirror: a bare string */ }

            if (!parsed || typeof parsed !== 'object' || typeof parsed.v !== 'string') {
                // Written by the Tizen-only mirror, which carried no timestamp. Upgrading
                // must not sign anyone out, so the switching flag above is all it gets.
                return raw;
            }

            if (typeof parsed.t !== 'number'
                || Date.now() - parsed.t > this.SESSION_MIRROR_MAX_AGE_MS) {
                return null;
            }
            return parsed.v;
        },

        _sessionRemove: function (key) {
            delete this._sessionMemory[key];
            try { sessionStorage.removeItem(key); } catch (e) { /* storage blocked */ }
            // Always clear the mirror: a stale copy would outlive every sign-out.
            try { localStorage.removeItem(this.SESSION_MIRROR_PREFIX + key); } catch (e) { /* ignore */ }
        },

        /// Drops every trace of an active profile session. Used by sign-out, the login
        /// route and the revert-to-master path, which must all clear both copies.
        clearProfileSession: function () {
            this._sessionRemove(this.config.activeSessionKey);
            this._sessionRemove('jellyfin_profiles_active_info');
        },

        isProfileSessionActive: function () {
            return !!this._sessionGet(this.config.activeSessionKey);
        },

        /// What the account signed in is to its household: 'main', 'full' or 'restricted'
        /// (a profile, by its type), or null outside a household. From the last list this
        /// browser was given; with none, a profile session for someone other than the stored
        /// main account counts as Restricted.
        householdRole: function () {
            let current = '';
            try { current = (typeof ApiClient !== 'undefined' && ApiClient) ? this.normalizeGuid(ApiClient.getCurrentUserId()) : ''; } catch (e) { return null; }
            if (!current) return null;
            let list = null;
            try { list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null'); } catch (e) { /* unreadable */ }
            if (Array.isArray(list)) {
                const me = list.find(p => p && this.normalizeGuid(p.profileUserId) === current);
                if (me) return me.isMaster ? 'main' : (me.profileType === 'Restricted' ? 'restricted' : 'full');
            }
            const st = this.readMasterState();
            if (!st) return null;
            if (this.normalizeGuid(st.masterUserId) === current) return 'main';
            return this.isProfileSessionActive() ? 'restricted' : null;
        },

        /// Owner decision, 7 Dec: a household profile never sees
        /// Jellyfin's password section (Profile page). Marked on <html> so the stylesheet
        /// hides it; the server's sign-in guard refusal of password changes stays as it is.
        /// On the route poll, so it costs nothing on a tick where the account is the one it
        /// was last decided for (tests/js/routetick.js); a new list resets it.
        _markHouseholdProfile: function () {
            const root = document.documentElement;
            if (!root || !root.classList) return;
            let current = '';
            try { current = (typeof ApiClient !== 'undefined' && ApiClient) ? String(ApiClient.getCurrentUserId() || '') : ''; } catch (e) { /* no client yet */ }
            // A managed session ("Change Kids' settings") is the profile, unrestricted.
            const key = current + (current && this.managedSession() ? '|managed' : '');
            if (key !== this._householdMarkFor) {
                this._householdMarkFor = key;
                const role = this.householdRole();
                this._householdRoleNow = role;
                root.classList.toggle('jpf-household-profile', role === 'full' || role === 'restricted');
                // A Restricted profile sees in Jellyfin's own settings what the apps show it:
                // its own subtitles, audio and picture (1.1.1: only those, an allowlist).
                root.classList.toggle('jpf-household-restricted', role === 'restricted' && key.indexOf('|managed') === -1);
                if (role === 'restricted') this._bindRestrictedKeys();
            }
            this._bindQuickConnectPage();
        },

        // ── Quick Connect (owner, 7 Dec; 1.1.0) ─────────────────────────────────────────
        // In a household, a code is approved through Homestead with the household PIN
        // (POST plugins/homestead/quickconnect/authorize), by the main account or a Full
        // profile, for its own account, as the apps ask it. Jellyfin's own approval stays
        // refused for profiles. A Restricted profile isn't offered it at all.

        /// On Jellyfin's Quick Connect page, for a household account: takes over its form.
        /// Costs a string test on every other route (it runs from the route poll).
        _bindQuickConnectPage: function () {
            const hash = (window.location && window.location.hash) || '';
            if (hash.indexOf('quickconnect') === -1) return;
            const input = document.getElementById('txtQuickConnectCode');
            const form = input && input.form;
            if (!form || form.getAttribute('data-jpf-qc')) return;
            const role = this._householdRoleNow !== undefined ? this._householdRoleNow : this.householdRole();
            if (!role) return;
            // The main account with no household PIN is asked to set one first, in the
            // dialog (owner decision, 7 Dec; parity item 7).
            form.setAttribute('data-jpf-qc', role);
            if (role === 'restricted') {
                const note = document.createElement('p');
                note.className = 'jpf-qc-note';
                note.textContent = t('quickConnect.restricted');
                form.parentNode.insertBefore(note, form);
                form.style.display = 'none';
                return;
            }
            form.addEventListener('submit', (e) => {
                e.preventDefault();
                e.stopImmediatePropagation();
                this.showQuickConnectDialog(String(input.value || '').trim());
            }, true);
        },

        _householdHasPin: function () {
            let list = null;
            try { list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null'); } catch (e) { return false; }
            const main = Array.isArray(list) ? list.find(p => p && p.isMaster && !p.isHomestead) : null;
            return !!(main && main.hasPin);
        },

        /// The code, then the household PIN on the round pad (which sends at the 4th digit).
        showQuickConnectDialog: function (code) {
            this.applyLook();
            const old = document.getElementById('profiles-qc-dialog');
            if (old) old.remove();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-qc-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            const close = () => dialog.remove();
            const step1 = () => {
                dialog.innerHTML = `
                    <div class="jpf-dialog" role="dialog" aria-modal="true" aria-labelledby="profiles-qc-title">
                        <h2 class="jpf-dialog-title" id="profiles-qc-title">${t('quickConnect.title')}</h2>
                        <p class="jpf-dialog-text">${t('quickConnect.intro')}</p>
                        <label for="profiles-qc-code" class="jpf-dialog-label">${t('quickConnect.code')}</label>
                        <input id="profiles-qc-code" class="jpf-dialog-input" type="text" inputmode="numeric" autocomplete="off" maxlength="12" value="${escapeHtml(code || '')}" />
                        <div id="profiles-qc-error" class="jpf-dialog-error" style="display:none;"></div>
                        <div class="jpf-actions">
                            <button id="profiles-qc-cancel" type="button" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                            <button id="profiles-qc-next" type="button" class="profiles-btn btn-primary">${t('quickConnect.next')}</button>
                        </div>
                    </div>`;
                const input = dialog.querySelector('#profiles-qc-code');
                const next = () => {
                    const value = String(input.value || '').trim();
                    if (!value) { input.focus(); return; }
                    step2(value);
                };
                dialog.querySelector('#profiles-qc-cancel').addEventListener('click', close);
                dialog.querySelector('#profiles-qc-next').addEventListener('click', next);
                input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); next(); } if (e.key === 'Escape') close(); });
                input.focus();
            };
            const step2 = (value) => {
                let list = null;
                try { list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null'); } catch (e) { /* none */ }
                const main = Array.isArray(list) ? list.find(p => p && p.isMaster && !p.isHomestead) : null;
                dialog.innerHTML = `<div class="jpf-dialog jpf-dialog-pin" role="dialog" aria-modal="true">${this._pinPadHtml({
                    profile: main, title: t('pin.enterMasterPin'),
                    inputId: 'profiles-qc-pin', errorId: 'profiles-qc-pin-error',
                    cancelId: 'profiles-qc-pin-cancel', cancelLabel: t('common.cancel'),
                    submitId: 'profiles-qc-pin-submit', submitLabel: t('common.submit'),
                    forgot: true
                })}</div>`;
                this._bindPinForgot(dialog);
                const pinInput = dialog.querySelector('#profiles-qc-pin');
                const err = dialog.querySelector('#profiles-qc-pin-error');
                const pad = this._bindPinPad(dialog, pinInput);
                let busy = false;
                const fail = (msg) => {
                    busy = false;
                    err.textContent = msg || t('pin.incorrectMasterPin');
                    err.style.display = 'block';
                    pinInput.value = '';
                    pad.error(true);
                };
                const send = () => {
                    const pin = String(pinInput.value || '');
                    if (busy || !pin) return;
                    busy = true;
                    pad.lock(true);
                    fetch(ApiClient.getUrl('plugins/homestead/quickconnect/authorize'), {
                        method: 'POST',
                        headers: this.jsonHeaders(ApiClient.accessToken()),
                        body: JSON.stringify({ Code: value, HouseholdPin: pin })
                    })
                    .then(res => {
                        if (res.status === 204 || res.ok) {
                            close();
                            this.showAlert(t('quickConnect.title'), t('quickConnect.approved'));
                            return null;
                        }
                        return res.text().then(serverText).then(text => fail(this._pinWording((text || '').trim())));
                    })
                    .catch(() => fail(t('errors.error')));
                };
                let typed = 0;
                pinInput.addEventListener('input', () => {
                    err.style.display = 'none';
                    pad.error(false);
                    const grew = pinInput.value.length > typed;
                    typed = pinInput.value.length;
                    if (grew && /^[0-9]{4}$/.test(pinInput.value)) send();
                });
                pinInput.addEventListener('keydown', (e) => { if (e.key === 'Enter') send(); if (e.key === 'Escape') close(); });
                dialog.querySelector('#profiles-qc-pin-submit').addEventListener('click', send);
                dialog.querySelector('#profiles-qc-pin-cancel').addEventListener('click', close);
                pinInput.focus();
            };
            // The main account with no household PIN sets one first, as the apps ask, with
            // /update's PIN (the same request the main account's own profile form sends),
            // then goes on to the code and the PIN.
            const setPinFirst = (then) => {
                let list = null;
                try { list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null'); } catch (e) { /* none */ }
                const main = Array.isArray(list) ? list.find(p => p && p.isMaster && !p.isHomestead) : null;
                let first = null;
                const ask = (title, body) => {
                    dialog.innerHTML = `<div class="jpf-dialog jpf-dialog-pin" role="dialog" aria-modal="true">
                        <p class="jpf-dialog-text">${body}</p>${this._pinPadHtml({
                        profile: main, title: title,
                        inputId: 'profiles-qc-newpin', errorId: 'profiles-qc-newpin-error',
                        cancelId: 'profiles-qc-newpin-cancel', cancelLabel: t('common.cancel'),
                        submitId: 'profiles-qc-newpin-submit', submitLabel: t('common.save')
                    })}</div>`;
                    const input = dialog.querySelector('#profiles-qc-newpin');
                    const err = dialog.querySelector('#profiles-qc-newpin-error');
                    const pad = this._bindPinPad(dialog, input);
                    const fail = (msg) => { err.textContent = msg; err.style.display = 'block'; input.value = ''; pad.error(true); };
                    const done = () => {
                        const pin = String(input.value || '');
                        if (!/^[0-9]{4}$/.test(pin)) return;
                        if (first === null) { first = pin; ask(t('quickConnect.confirmPin'), t('quickConnect.setPinBody')); return; }
                        if (pin !== first) { first = null; ask(t('quickConnect.setPinFirst'), t('quickConnect.pinMismatch')); return; }
                        pad.lock(true);
                        fetch(ApiClient.getUrl('plugins/homestead/update'), {
                            method: 'POST',
                            headers: this.jsonHeaders(ApiClient.accessToken()),
                            body: JSON.stringify({
                                profileId: main ? main.profileUserId : ApiClient.getCurrentUserId(),
                                profileName: main ? main.profileName : '',
                                avatarColor: main ? main.avatarColor : DEFAULT_AVATAR_COLOR,
                                transparentAvatar: main ? !!main.transparentAvatar : false,
                                pin: pin
                            })
                        })
                        .then(res => {
                            if (!res.ok) return res.text().then(serverText).then(text => { pad.lock(false); fail(this._pinWording((text || '').trim()) || t('errors.error')); });
                            // The household has a PIN now: remember it, then the code and the PIN.
                            try {
                                if (Array.isArray(list) && main) { main.hasPin = true; main.requiresPin = true; localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(list)); }
                            } catch (e) { /* storage blocked */ }
                            then();
                            return null;
                        })
                        .catch(() => { pad.lock(false); fail(t('errors.error')); });
                    };
                    let typed = 0;
                    input.addEventListener('input', () => {
                        err.style.display = 'none';
                        pad.error(false);
                        const grew = input.value.length > typed;
                        typed = input.value.length;
                        if (grew && /^[0-9]{4}$/.test(input.value)) done();
                    });
                    input.addEventListener('keydown', (e) => { if (e.key === 'Enter') done(); if (e.key === 'Escape') close(); });
                    dialog.querySelector('#profiles-qc-newpin-submit').addEventListener('click', done);
                    dialog.querySelector('#profiles-qc-newpin-cancel').addEventListener('click', close);
                    input.focus();
                };
                ask(t('quickConnect.setPinFirst'), t('quickConnect.setPinBody'));
            };

            document.body.appendChild(dialog);
            const start = () => { if (code) step2(code); else step1(); };
            if (this.householdRole() === 'main' && !this._householdHasPin()) setPinFirst(start);
            else start();
        },

        // ── Emergency disable ──────────────────────────────────────────────────────
        // An escape hatch for when the switcher itself is what is blocking the interface.
        // The administrator sets a long code in the plugin settings; entering it here shuts
        // the plugin down until the server restarts.
        //
        // Note the honest limit: this is script running inside the plugin, so it only helps
        // when the plugin is misbehaving, not when profiles.js fails to load or throws on
        // startup. In that case the answer is restarting Jellyfin or removing the plugin
        // folder, which is what the documentation says.
        //
        // Entry is a deliberate action rather than a keystroke sniffer. Watching everything
        // typed anywhere would burn the server's five-per-hour attempt budget on ordinary
        // typing — a search box would lock the real administrator out of their own escape
        // hatch.

        /// Tears the switcher down and stops every code path that could rebuild it.
        /// Setting the flag matters as much as the teardown: checkRoute runs on a 500 ms
        /// timer, so removing the overlay without it would have the gate back within half a
        /// second — failing in exactly the situation this feature exists for.
        applyPanicDisable: function (persist) {
            this._panicDisabled = true;
            this._releaseOverlayFocusTrap();
            // The cover is waiting for a gate this has just forbidden.
            this._dropCover();

            if (persist) {
                try {
                    localStorage.setItem(this.config.panicKey, String(Date.now()));
                } catch (e) { /* private mode — the in-memory flag still holds for this page */ }
            }

            this.removeProfileOverlay();

            this.stopInactivityTimer();
            document.body.classList.remove('profiles-no-scroll');
            document.documentElement.classList.remove('profiles-no-scroll');
            document.documentElement.style.removeProperty('opacity');
            try { localStorage.removeItem(this.config.switchingKey); } catch (e) { /* ignore */ }
        },

        /// On startup, honour a disable from a previous page load, then confirm it with the
        /// server. The flag is cleared once Jellyfin has restarted and the plugin is live
        /// again — the disable is meant to last until a restart, not forever.
        checkPersistedPanic: function () {
            let marked = false;
            try {
                marked = !!localStorage.getItem(this.config.panicKey);
            } catch (e) { /* storage unavailable — nothing to honour */ }
            if (!marked) return;

            // Apply first and ask afterwards: the request may be slow, and a gate that
            // appears for two seconds before vanishing is the behaviour being escaped.
            this.applyPanicDisable(/* persist */ false);

            fetch(ApiClient.getUrl('plugins/homestead/panic-state'), { cache: 'no-store' })
                .then(res => res.ok ? res.json() : Promise.reject(new Error('unavailable')))
                .then(state => {
                    const disabled = (state.disabled !== undefined ? state.disabled : state.Disabled) === true;
                    if (disabled) return;
                    try { localStorage.removeItem(this.config.panicKey); } catch (e) { /* ignore */ }
                    this._panicDisabled = false;
                    // The teardown above released the focus trap. Coming back to life has to
                    // put it back, or issue #16 returns for the rest of this page load.
                    this._bindOverlayFocusTrap();
                    this.checkRoute();
                })
                .catch(() => {
                    // Server unreachable: stay disabled. Erring towards "off" leaves the
                    // interface usable, which is the whole point.
                });
        },

        /// Shows the emergency link only once the server has said a code exists. Unknown
        /// counts as no — the feature is off by default, and advertising an escape hatch
        /// that cannot work is worse than not offering one.
        applyPanicLinkVisibility: function () {
            const link = document.getElementById('profiles-panic-link');
            if (!link) return;
            link.style.display = this._panicLinkAvailable === true ? '' : 'none';
        },

        bindPanicShortcut: function () {
            document.addEventListener('keydown', (e) => {
                // Ctrl+Shift+B. Chosen to be unreachable by accident and not to collide
                // with Jellyfin's own shortcuts. It is the way in when the switcher has
                // failed badly enough that no overlay renders at all.
                if (e.ctrlKey && e.shiftKey && (e.key === 'B' || e.key === 'b')) {
                    e.preventDefault();
                    this.showPanicPrompt();
                }
            });
        },

        showPanicPrompt: function () {
            if (document.getElementById('profiles-panic-dialog')) return;

            const dialog = document.createElement('div');
            dialog.id = 'profiles-panic-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            this.applyLook();

            dialog.innerHTML = `
                <div class="jpf-dialog" role="dialog" aria-modal="true" aria-labelledby="profiles-panic-title">
                    <h2 class="jpf-dialog-title" id="profiles-panic-title">${t('panic.emergencyDisable')}</h2>
                    <p class="jpf-dialog-text">
                        ${t('panic.dialogBody')}
                    </p>
                    <input type="password" id="profiles-panic-input" class="jpf-dialog-input" autocomplete="off" placeholder="${t('panic.emergencyCodePlaceholder')}" />
                    <div id="profiles-panic-error" class="jpf-dialog-error" style="display:none;"></div>
                    <div class="jpf-actions">
                        <button id="profiles-panic-cancel" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                        <button id="profiles-panic-submit" class="profiles-btn btn-danger">${t('panic.disable')}</button>
                    </div>
                </div>
            `;

            document.body.appendChild(dialog);

            const input = dialog.querySelector('#profiles-panic-input');
            const errDiv = dialog.querySelector('#profiles-panic-error');
            const submitBtn = dialog.querySelector('#profiles-panic-submit');
            const close = () => dialog.remove();

            dialog.querySelector('#profiles-panic-cancel').addEventListener('click', close);

            const submit = () => {
                const code = (input.value || '').trim();
                if (!code) return;

                submitBtn.disabled = true;
                submitBtn.textContent = t('panic.checking');
                errDiv.style.display = 'none';

                fetch(ApiClient.getUrl('plugins/homestead/panic'), {
                    method: 'POST',
                    headers: { 'Content-Type': 'application/json' },
                    body: JSON.stringify({ code: code })
                })
                .then(res => {
                    if (res.ok) {
                        // Tear the switcher down here and now rather than waiting for a
                        // reload: the person doing this is stuck, and telling them to
                        // reload a page they cannot use would not help.
                        close();
                        this.applyPanicDisable(/* persist */ true);
                        this.showAlert(t('panic.disabledTitle'), t('panic.disabledBody'));
                        return;
                    }
                    if (res.status === 429) throw new Error(t('panic.tooManyAttempts'));
                    throw new Error(t('panic.incorrectCode'));
                })
                .catch(err => {
                    errDiv.textContent = err.message || t('panic.incorrectCode');
                    errDiv.style.display = 'block';
                    submitBtn.disabled = false;
                    submitBtn.textContent = t('panic.disable');
                });
            };

            submitBtn.addEventListener('click', submit);
            input.addEventListener('keydown', (e) => {
                if (e.key === 'Enter') { e.preventDefault(); submit(); }
                if (e.key === 'Escape') { e.preventDefault(); close(); }
            });

            setTimeout(() => input.focus(), 50);
        },

        // ── Switcher preferences ───────────────────────────────────────────────────
        // Two independent settings, because they answer different questions:
        //
        //   askOnStartup     — does the "Who's Watching?" screen appear when the client
        //                      loads? (Once per browser session, not per home visit.)
        //   switcherLocation — 'button' (Homestead's floating header button) or 'menu'
        //                      (a row in Jellyfin's own user menu, no floating button).
        //
        // These were one setting in 1.3.1-beta, which could not express "ask me on startup
        // but put the switcher in Jellyfin's menu" — the combination issue #14 asked for.
        //
        // checkRoute has to decide about the gate long before a network round trip could
        // answer, so both are mirrored into localStorage and read synchronously, with the
        // server refreshing the copy in the background on every load.

        /// The cached preferences, or null when we have not learned them for this account.
        /// Null means "do not raise the gate yet" — a wrong guess that way costs a moment of
        /// home screen, whereas wrongly assuming a gate throws a full-screen overlay at
        /// somebody who deliberately turned it off, on every single load.
        getSwitcherPrefs: function () {
            if (this._switcherPrefs) return this._switcherPrefs;

            try {
                const cached = JSON.parse(localStorage.getItem(this.config.switcherModeKey) || 'null');
                if (!cached) return null;

                // The cache belongs to one account. On a shared browser the next person to
                // sign in must not inherit it, so it only counts when it matches either the
                // signed-in user or the master profile behind the active sub-profile.
                const cachedMaster = this.normalizeGuid(cached.masterUserId);
                const currentUserId = (typeof ApiClient !== 'undefined' && ApiClient)
                    ? this.normalizeGuid(ApiClient.getCurrentUserId()) : '';
                const masterState = this.readMasterState();
                const knownMaster = masterState ? this.normalizeGuid(masterState.masterUserId) : '';
                if (!cachedMaster || (cachedMaster !== currentUserId && cachedMaster !== knownMaster)) return null;

                // 1.1.5: the location is always the menu (there is no floating button), and a
                // cache from 1.3.1-beta (a single "mode") is no longer read: it is refetched.
                if (typeof cached.askOnStartup !== 'boolean') return null;
                const prefs = { askOnStartup: cached.askOnStartup, location: 'menu' };

                this._switcherPrefs = prefs;
                return prefs;
            } catch (e) { /* unreadable cache — fall through and refetch */ }

            return null;
        },

        // ── One device opting out of the household answer ──────────────────────────
        //
        // askOnStartup is a household setting: set it on the phone and the TV follows. That
        // is right for most homes and wrong for the ones where the TV in the living room
        // should always ask and the tablet that only one person touches never should. The
        // "Use the same answer on all my devices" box turns the household answer off for
        // *this* device only — the flag itself never leaves the machine, so the other
        // devices carry on exactly as before rather than being dragged into per-device mode
        // by a choice made somewhere they cannot see.
        //
        // Re-checking it POSTs this device's answer up, so the household adopts what is on
        // screen at the moment the box is ticked. The alternative — snapping back to
        // whatever the server still held — silently discards the choice the person is
        // looking at while they tick the box.
        //
        // Only the startup question is per-device. switcherLocation stays household-wide:
        // it decides whether the floating button exists at all, and a household where that
        // answer differs per device has no consistent place to reach the switcher.

        /// Account ids this device may honour a stored answer for, most specific first.
        ///
        /// [0] is where a new answer is filed — the master when one is known, so every
        /// profile in the household shares one answer per device. The rest of the list is
        /// what a *read* will accept, which is the same rule getSwitcherPrefs applies to
        /// its cache: an entry left by whoever used this browser last must never apply to
        /// the person using it now.
        _deviceGateIds: function () {
            let master = '';
            try {
                const masterState = this.readMasterState();
                if (masterState) master = this.normalizeGuid(masterState.masterUserId);
            } catch (e) { /* unreadable — the signed-in user will do */ }

            let current = '';
            try {
                if (typeof ApiClient !== 'undefined' && ApiClient) {
                    current = this.normalizeGuid(ApiClient.getCurrentUserId());
                }
            } catch (e) { /* no client yet */ }

            const ids = [];
            if (master) ids.push(master);
            if (current && current !== master) ids.push(current);
            return ids;
        },

        /// This device's stored entry, or null when it follows the household.
        ///
        /// Cached in memory because shouldAskOnStartup is on the 500 ms route poll, and an
        /// uncached parse here would put a synchronous storage read and a JSON.parse on
        /// every tick for the entire life of the page. tests/js/routetick.js fails if it
        /// does.
        _readDeviceGate: function () {
            if (this._deviceGateLoaded) return this._deviceGate;

            let raw = null;
            try { raw = localStorage.getItem(this.config.deviceGateKey); } catch (e) { /* blocked */ }

            // Nothing stored at all — the overwhelmingly common case, and true regardless
            // of who is signed in, so it is safe to settle on straight away.
            if (!raw) {
                this._deviceGate = null;
                this._deviceGateLoaded = true;
                return null;
            }

            // Something is stored but we do not yet know who this is: init runs before
            // sign-in on a fresh load. Answer "no entry" for now without caching it, or the
            // device's own answer would be ignored for the rest of the page's life.
            const ids = this._deviceGateIds();
            if (!ids.length) return null;

            let entry = null;
            try {
                const all = JSON.parse(raw);
                if (all && typeof all === 'object') {
                    for (let i = 0; i < ids.length && !entry; i++) {
                        const e = all[ids[i]];
                        if (e && typeof e === 'object') entry = e;
                    }
                }
            } catch (e) { /* corrupt — treat as following the household */ }

            this._deviceGate = entry;
            this._deviceGateLoaded = true;
            return entry;
        },

        /// True when this device follows the household's answer, which is the default and
        /// what every device did before this setting existed.
        isGateSynced: function () {
            const entry = this._readDeviceGate();
            return !entry || entry.synced !== false;
        },

        /// This device's own answer, or null when it has none and should follow the
        /// household. Null rather than a boolean so "no opinion" cannot be mistaken for
        /// "do not ask".
        getDeviceGatePref: function () {
            const entry = this._readDeviceGate();
            return (entry && entry.synced === false && typeof entry.askOnStartup === 'boolean')
                ? entry.askOnStartup
                : null;
        },

        /// Records how this device answers the startup question, or clears the entry when
        /// it goes back to following the household. Returns false if storage refused, so a
        /// caller can say so rather than showing a state that was never stored.
        setDeviceGate: function (synced, askOnStartup) {
            const ids = this._deviceGateIds();
            if (!ids.length) return false;

            try {
                let all = JSON.parse(localStorage.getItem(this.config.deviceGateKey) || 'null');
                if (!all || typeof all !== 'object') all = {};

                // Clear every id this device would read, not just the one it writes. A
                // household that used a sub-profile before the master would otherwise leave
                // an entry behind that the next read finds and honours.
                ids.forEach(id => { delete all[id]; });
                if (!synced) all[ids[0]] = { synced: false, askOnStartup: askOnStartup === true };

                if (Object.keys(all).length) {
                    localStorage.setItem(this.config.deviceGateKey, JSON.stringify(all));
                } else {
                    localStorage.removeItem(this.config.deviceGateKey);
                }
            } catch (e) {
                return false;
            }

            this._deviceGateLoaded = false;
            this._deviceGate = null;
            return true;
        },

        /// True only when we know the startup prompt is wanted. Unknown reads as false so
        /// the gate is never raised on a guess.
        shouldAskOnStartup: function () {
            // A device keeping its own answer knows it without the server, so this settles
            // on the first paint instead of waiting for the preferences request.
            const own = this.getDeviceGatePref();
            if (own !== null) return own;

            const p = this.getSwitcherPrefs();
            return !!p && p.askOnStartup === true;
        },

        _cacheSwitcherPrefs: function (askOnStartup, location, masterUserId) {
            this._switcherPrefs = { askOnStartup: askOnStartup, location: location };
            // The server's answer names the master, so by here we know who this is even if
            // we did not when the device entry was first looked for. Re-read it once rather
            // than leaving a "no entry" answer that was only true before sign-in.
            this._deviceGateLoaded = false;
            this._deviceGate = null;
            try {
                localStorage.setItem(this.config.switcherModeKey, JSON.stringify({
                    askOnStartup: askOnStartup,
                    location: location,
                    masterUserId: masterUserId
                }));
            } catch (e) { /* storage full or blocked — the in-memory copy still works */ }
        },

        // ── Look ───────────────────────────────────────────────────────────────────
        // Homestead's screens match the Jellyfin theme on the page (see homesteadLook).
        // The result goes on <html> as --jpf-* custom properties, which only Homestead's
        // own rules read, plus data-jpf-look ("matched" or "starkfin") and, on a light
        // background, the class jpf-look-light.

        /// The administrator's "Always use the Starkfin look", from the preferences answer;
        /// until that arrives, what this browser was last told for this account.
        _alwaysStarkfin: null,
        _lookKey: '',

        /// The cached look for each account:
        /// { users: { normalisedUserId: { bg, image, accent, always } } }. `bg` is the
        /// background colour the head script paints the startup cover with; `image` and
        /// `accent` are the last reading of Jellyfin's paint, used while the page can't be
        /// read yet; `always` is the switch, so the first paint is already in the right look.
        _readLookCache: function () {
            let raw = null;
            try { raw = JSON.parse(localStorage.getItem(this.config.lookKey) || 'null'); } catch (e) { /* unreadable */ }
            const cache = { users: {} };
            const str = v => (typeof v === 'string' ? v : '');
            if (raw && raw.users && typeof raw.users === 'object') {
                Object.keys(raw.users).forEach(k => {
                    const v = raw.users[k];
                    if (v && typeof v === 'object') {
                        cache.users[k] = { bg: str(v.bg), image: str(v.image), accent: str(v.accent), always: v.always === true };
                    }
                });
            }
            return cache;
        },

        _currentUserKey: function () {
            try {
                if (typeof ApiClient !== 'undefined' && ApiClient) return this.normalizeGuid(ApiClient.getCurrentUserId());
            } catch (e) { /* no client yet */ }
            return '';
        },

        /// What Jellyfin painted: the computed background of .backgroundContainer, then of
        /// <html>, and the accent, read from a hidden button wearing Jellyfin's
        /// `button-submit` class (its primary button). The probe is used because no
        /// primary button is on the page most of the time, and the class is what every
        /// Jellyfin theme and custom CSS colours.
        _readJellyfinPaint: function () {
            const layer = (el) => {
                if (!el) return null;
                const cs = getComputedStyle(el);
                return { color: cs.backgroundColor, image: cs.backgroundImage };
            };
            const paint = {
                layers: [layer(document.querySelector('.backgroundContainer')), layer(document.documentElement)],
                accent: ''
            };
            const host = document.body || document.documentElement;
            if (host) {
                const probe = document.createElement('button');
                probe.type = 'button';
                probe.className = 'raised button-submit emby-button';
                probe.tabIndex = -1;
                probe.setAttribute('aria-hidden', 'true');
                probe.style.cssText = 'position:absolute;left:-9999px;top:0;visibility:hidden;pointer-events:none;transition:none';
                host.appendChild(probe);
                try {
                    const cs = getComputedStyle(probe);
                    const fill = parseCssColor(cs.backgroundColor);
                    const stops = gradientColors(cs.backgroundImage);
                    paint.accent = fill && fill[3] > 0 ? cs.backgroundColor : (stops.length ? cssColor(stops[0]) : '');
                } finally {
                    probe.parentNode.removeChild(probe);
                }
            }
            return paint;
        },

        /// Reads the page and puts the look on it. Called when a Homestead screen opens
        /// (the gate, every dialog, Settings) and when the switch changes, never from the
        /// route poll. Writes nothing when the answer hasn't changed.
        applyLook: function () {
            const root = document.documentElement;
            if (!root) return null;
            const userId = this._currentUserKey();
            const cache = this._readLookCache();
            const cached = userId ? cache.users[userId] : null;

            let look;
            let paint = null;
            try {
                const always = this._alwaysStarkfin !== null ? this._alwaysStarkfin : !!(cached && cached.always);
                if (!always) {
                    paint = this._readJellyfinPaint();
                    // At startup Jellyfin's theme stylesheet can still be on its way, and then
                    // there is nothing to read. The last reading for this account stands in
                    // until it lands, rather than a flash of the Starkfin look.
                    if (!resolveJellyfinPaint(paint.layers) && cached && cached.bg) {
                        paint = { layers: [{ color: cached.bg, image: cached.image }], accent: cached.accent, fromCache: true };
                    }
                }
                look = homesteadLook(paint, always);
            } catch (e) {
                look = homesteadLook(null, true);
            }

            // A look that can't be written must never stop the screen opening: the sheet's
            // own values (the Starkfin look) stay.
            const key = look.mode + JSON.stringify(look.tokens);
            if (key !== this._lookKey) {
                try {
                    Object.keys(look.tokens).forEach(k => root.style.setProperty(k, look.tokens[k]));
                    root.setAttribute('data-jpf-look', look.mode);
                    if (root.classList) root.classList.toggle('jpf-look-light', look.light);
                    this._lookKey = key;
                } catch (e) { /* no style on this element: keep the sheet's look */ }
            }

            // Remembered for the next load: the cover's colour, and this reading.
            if (userId && !(paint && paint.fromCache)) {
                try {
                    const entry = {
                        bg: look.tokens['--jpf-bg'],
                        image: look.mode === 'matched' ? look.tokens['--jpf-bg-image'].replace(/^none$/, '') : '',
                        accent: look.mode === 'matched' && paint ? String(paint.accent || '') : '',
                        always: look.mode === 'starkfin' && this._alwaysStarkfin === true
                    };
                    const old = cache.users[userId];
                    if (!old || ['bg', 'image', 'accent', 'always'].some(f => old[f] !== entry[f])) {
                        // Re-inserted so the most recent is last, and capped at twenty accounts.
                        delete cache.users[userId];
                        cache.users[userId] = entry;
                        const ids = Object.keys(cache.users);
                        ids.slice(0, Math.max(0, ids.length - 20)).forEach(k => { delete cache.users[k]; });
                        localStorage.setItem(this.config.lookKey, JSON.stringify(cache));
                    }
                } catch (e) { /* storage full or blocked — the page still has its look */ }
            }
            return look;
        },

        /// applyLook now and again shortly after: at startup Jellyfin's theme stylesheet can
        /// still be loading when the gate is drawn, and until it lands there is nothing to
        /// read (the Starkfin look shows meanwhile).
        _applyLookSoon: function () {
            this.applyLook();
            if (this._lookTimers) this._lookTimers.forEach(clearTimeout);
            this._lookTimers = [400, 1500].map(ms => setTimeout(() => this.applyLook(), ms));
        },

        /// Records the switch from the preferences answer and re-applies when it moved.
        _setLookPrefs: function (prefs) {
            const raw = prefs.alwaysStarkfinLook !== undefined ? prefs.alwaysStarkfinLook : prefs.AlwaysStarkfinLook;
            const always = raw === true;
            if (always === this._alwaysStarkfin) return;
            this._alwaysStarkfin = always;
            this.applyLook();
        },

        /// How often coming back to the app may re-read the preferences. A television
        /// woken from standby, a phone unlocked: once a minute is plenty, and it keeps a
        /// tab being flicked between from asking every time.
        SETTINGS_REFRESH_MS: 60000,

        /// Picks up a changed preference (the Starkfin look switch among them) without a
        /// reload.
        ///
        /// Preferences used to arrive once per page load, so an administrator's change
        /// showed nothing until the app was restarted. Three signals now re-read it:
        ///   - 'jpf-settings-changed' on this window, which the admin page dispatches after
        ///     a save — it runs inside jellyfin-web, in the same window as this script;
        ///   - a write to SETTINGS_EPOCH_KEY from another tab, which the admin page also
        ///     makes, and which arrives here as a 'storage' event;
        ///   - the page becoming visible again, at most once a minute.
        /// None of these is on the route poll, which must not grow (see checkRoute).
        _bindSettingsRefresh: function () {
            if (this._settingsRefreshBound || typeof window === 'undefined' || !window.addEventListener) return;
            this._settingsRefreshBound = true;
            const refresh = () => {
                this._lastSettingsRefresh = Date.now();
                this.loadSwitcherPrefs();
            };
            window.addEventListener('jpf-settings-changed', refresh);
            window.addEventListener('storage', (e) => {
                if (e && e.key === 'jellyfin_profiles_settings_epoch') refresh();
            });
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState !== 'visible') return;
                if (Date.now() - (this._lastSettingsRefresh || 0) < this.SETTINGS_REFRESH_MS) return;
                refresh();
            });
        },

        /// Refreshes the cached preferences from the server. Called once per page load;
        /// re-runs the route check afterwards so a first-ever load on a new device settles
        /// into the right behaviour without the user having to navigate.
        loadSwitcherPrefs: function () {
            if (this._switcherPrefsLoading) return;
            if (typeof ApiClient === 'undefined' || !ApiClient || !ApiClient.accessToken()) return;

            this._switcherPrefsLoading = true;
            fetch(ApiClient.getUrl('plugins/homestead/preferences'), {
                cache: 'no-store',
                headers: this.getAuthHeaders(ApiClient.accessToken())
            })
            .then(res => res.ok ? res.json() : Promise.reject(new Error('preferences unavailable')))
            .then(prefs => {
                const askRaw = prefs.askOnStartup !== undefined ? prefs.askOnStartup : prefs.AskOnStartup;
                const master = prefs.masterUserId || prefs.MasterUserId;
                // 1.1.1.1: an administrator outside a household is offered no Who's Watching,
                // Add profile or Manage Profiles (the owner's rule, as in the apps).
                if ((prefs.administratorOutsideHousehold !== undefined ? prefs.administratorOutsideHousehold : prefs.AdministratorOutsideHousehold) === true) {
                    this._markAdminOutsideHousehold(master);
                } else if (master && this._adminCheckedFor !== this.normalizeGuid(master)) {
                    // 1.1.2.1: an administrator main account is drawn as a household account only
                    // once the server has said it is one (see _currentAccount); draw it now.
                    this._adminCheckedFor = this.normalizeGuid(master);
                    this._homesteadAccountFor = null;
                    this._homesteadHash = null;
                }

                // The script is served by its own server, which always sends askOnStartup.
                // switcherLocation is deprecated and always "menu" (1.1.5).
                const ask = typeof askRaw === 'boolean' ? askRaw : true;
                const location = 'menu';

                const emergency = (prefs.emergencyCodeConfigured !== undefined
                    ? prefs.emergencyCodeConfigured
                    : prefs.EmergencyCodeConfigured) === true;

                const before = this._switcherPrefs;
                const changed = !before || before.askOnStartup !== ask || before.location !== location;
                this._cacheSwitcherPrefs(ask, location, master);
                this._panicLinkAvailable = emergency;
                this._setLookPrefs(prefs);
                // The gate may already be on screen — reveal or hide the link in place
                // rather than waiting for the next load.
                this.applyPanicLinkVisibility();
                this._switcherPrefsLoading = false;
                // Only re-check when the answer actually moved; checkRoute runs on a timer
                // anyway and this avoids a redundant pass on every load.
                if (changed) this.checkRoute();
            })
            .catch(() => {
                this._switcherPrefsLoading = false;
                // Server unreachable or an older plugin build: fall back to the historical
                // behaviour rather than leaving the gate permanently suppressed.
                if (!this._switcherPrefs) this._switcherPrefs = { askOnStartup: true, location: 'button' };
                // Settle this too. Leaving it unknown would have the route check re-request
                // on every poll, and an emergency link we cannot vouch for stays hidden.
                if (this._panicLinkAvailable === null) this._panicLinkAvailable = false;
            });
        },

        validateSessionState: function () {
            const apiClient = ApiClient;
            if (!apiClient) return;

            if (this._isSignInRoute()) {
                localStorage.removeItem(this.config.masterStorageKey);
                this.clearProfileSession();
                return;
            }

            const currentToken = apiClient.accessToken();
            if (!currentToken) {
                // If ApiClient token is empty, check if we are truly logged out of Jellyfin.
                // During initial page load, ApiClient.accessToken() is temporarily empty
                // while the web app initializes, but 'jellyfin_credentials' in localStorage
                // still contains the active session token.
                let isLoggedOut = true;
                try {
                    const credsStr = localStorage.getItem('jellyfin_credentials');
                    if (credsStr) {
                        const creds = JSON.parse(credsStr);
                        if (creds && Array.isArray(creds.Servers) && creds.Servers.some(s => !!s.AccessToken)) {
                            isLoggedOut = false;
                        }
                    }
                } catch (e) {}

                if (isLoggedOut) {
                    localStorage.removeItem(this.config.masterStorageKey);
                    this.clearProfileSession();
                }
                return;
            }

            // Reading the state also retires a master token an earlier version left in this
            // browser, ending that session on the server; see readMasterState.
            //
            // This used to go on to a second step. If the app had been closed while a profile
            // was in use, it put the stored master token back and reloaded, so the gate came
            // up signed in as the master. That step was the reason the master token lived in
            // the browser at all, and it meant closing a tab left the least restricted account
            // in the house signed in behind a picture of a picker. It also needed a backstop
            // against reloading forever (_revertReloadAllowed), which went with it.
            //
            // Now the session in use stays in use. checkRoute still raises the gate over it
            // when the household asks on startup, because the active-profile marker is gone
            // with the tab — and every way out of the gate, the master included, is a /switch
            // the server checks.
            this.readMasterState();
        },

        /// Homestead: only the main account can open a profile. The
        /// server answers a profile's token on /switch and /verify-pin with 403 and
        /// X-Homestead-Refusal: main-account-required. There is no main-account token in this
        /// browser to fall back on (the switcher drops it on purpose), so the only way on is
        /// the main account's password: the profile's own session is ended and the browser
        /// goes to Jellyfin's sign-in page, rather than leaving a spinner up.
        _isMainAccountRequired: function (res) {
            try {
                return !!res && res.status === 403 && !!res.headers
                    && res.headers.get('X-Homestead-Refusal') === 'main-account-required';
            } catch (e) {
                return false;
            }
        },

        handleMainAccountRequired: function () {
            console.warn('Homestead: only the main account can open profiles. Signing this profile out so the main account can sign in with its password.');
            try {
                const token = (typeof ApiClient !== 'undefined' && ApiClient && typeof ApiClient.accessToken === 'function')
                    ? ApiClient.accessToken() : null;
                if (token) this._endSession(token);
            } catch (e) { /* never worth failing over */ }
            this.handleSessionExpired();
        },

        handleSessionExpired: function () {
            console.warn("Homestead: Master session expired or invalid. Redirecting to login.");
            localStorage.removeItem(this.config.masterStorageKey);
            this._forgetMainToken();
            this.clearProfileSession();
            
            const apiClient = ApiClient;
            if (apiClient) {
                if (typeof apiClient.clearUser === 'function') {
                    apiClient.clearUser();
                } else if (typeof apiClient.logout === 'function') {
                    apiClient.logout();
                }
            }
            
            window.location.hash = '#/login';
            window.location.reload();
        },

        /// An administrator account outside a household (the owner's rule, as in the apps): it
        /// can't add profiles or be a household's main account, so Homestead offers it no
        /// Who's Watching, Add profile or Manage Profiles, and treats it as no household
        /// account at all on the web. The server refuses /create for it as well.
        _markAdminOutsideHousehold: function (userId) {
            this._adminOutsideFor = this.normalizeGuid(userId || '');
            try { localStorage.removeItem('jellyfin_profiles_cached_list'); } catch (e) { /* storage blocked */ }
            this._homesteadAccountFor = null;
            this._homesteadAccount = null;
            this._householdMarkFor = null;
            // 1.1.2.3: the pages are looked at again, so the menu page's "Profiles" note is
            // drawn when the answer comes after the page (a reload on it: live, 8 Dec).
            this._homesteadHash = null;
            // 1.1.2.1: anything of ours a household list left from before was drawn with (the
            // menu page's picture, name, Switch profile and PIN rows) goes; Jellyfin's title,
            // which our section stood in for, comes back.
            try {
                Array.prototype.forEach.call(document.querySelectorAll('#jpf-menu-head, .jpf-menu-switch, .jpf-menu-pin'), el => el.remove());
                Array.prototype.forEach.call(document.querySelectorAll('.jpf-replaced-title'), el => el.classList.remove('jpf-replaced-title'));
            } catch (e) { /* no page */ }
            if (document.getElementById('profiles-gate-overlay')) this.removeProfileOverlay();
            this._dropCover();
            this._revealPage();
        },

        _isAdminOutsideHousehold: function () {
            if (!this._adminOutsideFor) return false;
            try { return this.normalizeGuid(ApiClient.getCurrentUserId()) === this._adminOutsideFor; } catch (e) { return false; }
        },

        interceptHomeAndShowProfiles: function () {
            const apiClient = ApiClient;
            if (!apiClient) return;

            const currentUserId = apiClient.getCurrentUserId();
            const token = apiClient.accessToken();

            // Not a reason to drop the cover. During startup jellyfin-web sits on /web/ —
            // which is home as far as isHomeRoute can tell — before it knows who is signed
            // in, and the route poll asks again next tick. Taking the cover down here put
            // the flash straight back. A sign-in page is not home, so checkRoute drops it
            // there; anything else is the backstop's.
            if (!currentUserId || !token) return;
            if (this._isAdminOutsideHousehold()) {
                this._dropCover();
                return;
            }

            this._holdCoverForGate();

            // Listed as whoever is signed in. The household's master is learned from the list
            // (fetchAndRenderProfiles) rather than assumed to be the current user, which it is
            // not when a profile was signed into directly — a profile's PIN works on the web
            // sign-in page too once other apps' sign-in is on.
            const known = this.readMasterState();
            this.fetchAndRenderProfiles(apiClient, known ? known.masterUserId : currentUserId, known && known.token ? known.token : token);
        },

        /// Drops the prefetch cache so the next render is guaranteed to hit the server.
        /// Must be called after anything that changes profile state — otherwise the render
        /// that follows a save shows the pre-save snapshot.
        invalidateProfileCache: function () {
            this.cachedProfiles = [];
            this._profilePrefetchPending = false;
        },

        /// Renders the profile grid.
        ///
        /// `forceRefresh` bypasses the prefetch cache and is REQUIRED after any mutation
        /// (create / edit / delete). The cache exists only to make opening the switcher from
        /// the home screen flash-free; serving it after a save showed stale data — a freshly
        /// saved PIN still read as "No PIN" until the page was reloaded.
        fetchAndRenderProfiles: function (apiClient, masterUserId, masterToken, forceRefresh) {
            // Recorded, not claimed: several callers have already taken a ticket and are
            // finishing by coming back to the grid, and claiming a new one here would
            // invalidate theirs. This only needs to know whether the screen moved on while
            // the list was in flight — Settings, or a profile form, drawn over by a slow
            // grid was the same race the tickets were added for.
            const ticket = this._navTicket;

            if (forceRefresh) {
                this.invalidateProfileCache();
            } else if (this.cachedProfiles && this.cachedProfiles.length) {
                // Consume the prefetch exactly once, then drop it.
                const profiles = this.cachedProfiles;
                this.invalidateProfileCache();
                (this._i18nReady || Promise.resolve()).then(() => this.showProfileOverlay(profiles));
                return;
            }

            const url = apiClient.getUrl(`plugins/homestead/list`);

            fetch(url, {
                // Never let a conditional/heuristic cache answer this — it drives the
                // PIN and library state shown in the editor.
                cache: 'no-store',
                headers: this.getAuthHeaders(masterToken)
            })
            .then(res => {
                if (res.status === 401) {
                    // The kept main session was rejected (signed out elsewhere, revoked): forget
                    // it and list again with the session in use, which is the 1.0.5 picker.
                    const current = apiClient.accessToken();
                    if (masterToken && current && masterToken !== current) {
                        this._forgetMainToken();
                        this.fetchAndRenderProfiles(apiClient, masterUserId, current, forceRefresh);
                        throw new Error('Kept main session rejected');
                    }
                    this.handleSessionExpired();
                    throw new Error("Unauthorized");
                }
                return res.json();
            })
            .then(profiles => {
                // Not a reason to drop the startup cover: the route poll re-asks for the
                // list on every tick until the gate exists, so a stale ticket is usually
                // just one of those duplicates arriving after another has drawn the gate —
                // or before it, with the gate still on its way. Dropping here showed home
                // through the gate's fade. A cover nothing replaces is the backstop's.
                if (!this.navIsCurrent(ticket)) return;
                const normalized = this.normalizeProfiles(profiles);
                // The household's own master: the master tile that is not a linked Homestead.
                // Only its id is kept — see readMasterState.
                const ownMaster = normalized.find(p => p.isMaster && !p.isHomestead);
                // 1.1.1.1: an administrator with no household gets no Who's Watching at all.
                if (ownMaster && ownMaster.isAdministrator && !normalized.some(p => !p.isMaster)) {
                    this._markAdminOutsideHousehold(ownMaster.profileUserId);
                    return;
                }
                if (ownMaster) this.writeMasterState(ownMaster.profileUserId);
                // The session in use is the household's main account: keep it (see
                // _readMainToken). Another main account signing in replaces the last one.
                if (ownMaster && masterToken === apiClient.accessToken()
                    && this.normalizeGuid(apiClient.getCurrentUserId()) === this.normalizeGuid(ownMaster.profileUserId)) {
                    this._storeMainToken(masterToken, ownMaster.profileUserId);
                }
                // Deliberately NOT stored in cachedProfiles: that field is the one-shot
                // prefetch buffer, and repopulating it here made the *next* call short-circuit
                // to data that was already stale.
                localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(normalized));
                this._homesteadAccountFor = null;
                this._householdMarkFor = null;
                return (this._i18nReady || Promise.resolve()).then(() => this.showProfileOverlay(normalized));
            })
            .catch(err => {
                if (err && err.message === 'Kept main session rejected') return;
                // 1.1.3: cut off because the page is going (a reload): nothing is known about
                // the household, so the main account isn't forgotten. It was, and the next page
                // had no Who's Watching to land on (staging, 8 Dec).
                if (this._pageLeaving) return;
                // 1.1.3: the request itself didn't get through (a network error, or Jellyfin's
                // start cutting it off): nothing is known about the household, so nothing is
                // forgotten, the switcher isn't left marked open, and Done's landing tries again.
                if (err && err.name === 'TypeError' && /fetch|network|load failed/i.test(String(err.message || ''))) {
                    console.warn('Homestead: the profile list could not be fetched; trying again.', err);
                    this._dropCover();
                    this._switcherOpen = false;
                    if (this._landOnEdit) { this._landOnEdit = null; this.isManageMode = false; this._managedReturnDone = false; }
                    return;
                }
                console.error("Failed to load sub-profiles:", err);
                // No gate is coming from this attempt. The poll will try again and the
                // home screen may show in between — which is the honest state of things.
                this._dropCover();
                localStorage.removeItem(this.config.masterStorageKey);
            });
        },

        showProfileOverlay: function (profiles) {
            // Always stop the inactivity timer when showing the profile selector
            this.stopInactivityTimer();

            // Warm the account-wide form data now, while the user is still reading the
            // grid. Opening a profile then costs one request rather than five, which is
            // the difference between instant and the several-second wait that made
            // people click a second time.
            try {
                // Only for the master: the forms are the master's, and a profile's own
                // session would fetch the profile's libraries rather than the household's.
                // 1.1.13: only while the main account is the session in use. From a profile session the
                // kept main session is locked on the server until the household PIN is typed, so the
                // forms are fetched when they open, after the PIN.
                const warmState = this.readMasterState();
                if (warmState && warmState.token && this.isSignedInAsMaster(warmState)) {
                    this.fetchSharedFormData(ApiClient, warmState).catch(() => {
                        // A cold prefetch failing is not an error anyone needs to see;
                        // the form will retry and report it properly if it still fails.
                    });
                }
            } catch (e) { /* no master state yet — the form will fetch on demand */ }
            this._overlayMountTime = Date.now();

            // Returning to the grid replaces the modal contents, so any document-level
            // listeners the previous form registered are now bound to detached nodes.
            this.clearManagedDocumentListeners();

            const skinHeader = document.querySelector('.skinHeader');
            if (skinHeader) skinHeader.style.display = 'none';

            // Do NOT apply filter:blur to #view-home — it triggers a GPU compositing
            // layer creation which causes a one-frame white flash on first paint.
            // The overlay's solid-dark background makes the blur redundant anyway.

            let overlay = document.getElementById('profiles-gate-overlay');
            if (!overlay) {
                overlay = document.createElement('div');
                overlay.id = 'profiles-gate-overlay';
                // Start at opacity 0 so the browser creates the compositing layer
                // silently.  We fade it in via rAF once it exists in the DOM.
                overlay.style.opacity = '0';
                document.body.appendChild(overlay);
            }

            // Disable scrolling
            document.body.classList.add('profiles-no-scroll');
            document.documentElement.classList.add('profiles-no-scroll');

            // Keep a stable reference to the profiles being shown so that
            // back-navigation (PIN cancel, master PIN cancel, promptMasterPinEntry)
            // can re-show the grid without depending on cachedProfiles, which is
            // intentionally cleared after first use.
            this.currentProfiles = profiles;
            // Read Jellyfin's paint as the screen opens (and again shortly, in case its
            // theme stylesheet is still on its way).
            this._applyLookSoon();
            this.renderOverlayContent(overlay, profiles);

            // Reveal the page NOW — the overlay covers the home screen so there
            // is no blank-page flash.  checkRoute() skipped _revealPage() earlier
            // specifically so we could do it here at the right moment.
            this._viewShowFired = true; // overlay is rendered; treat this as view-ready
            this._revealPage();

            // Two rAF calls: first lets the browser paint with opacity:0 (compositing
            // layer created silently), second begins the CSS opacity transition.
            requestAnimationFrame(() => requestAnimationFrame(() => {
                overlay.style.opacity = ''; // CSS transition takes over
                // The startup cover comes down once the fade has finished and the gate is
                // opaque — dropping it at the start of the fade showed home through a
                // half-transparent gate, which is the flash again. The cover is the same
                // colour as the gate, so the fade itself is not lost.
                if (this._coverUp) {
                    this._coverHeldForGate = true;
                    setTimeout(() => this._dropCover(), this.GATE_FADE_MS);
                }
            }));

            // Auto-focus the first interactive element so TV/keyboard users
            // don't need to Tab before they can navigate the profile grid.
            setTimeout(() => {
                const first = overlay.querySelector('[tabindex="0"], button, input');
                if (first) first.focus();
            }, 100);
        },

        /// 1.1.19 (owner, 13 Dec): per-profile library artwork is removed. A browser that ran
        /// an older version may still hold its cached rules and have the tile stylesheet on
        /// the page; both go, so no library keeps a picture nobody can change any more.
        _dropOldTileArt: function () {
            try { localStorage.removeItem('jellyfin_profiles_library_art'); } catch (e) { /* storage off */ }
            const style = document.getElementById('profiles-library-art');
            if (style && typeof style.remove === 'function') style.remove();
        },

        // ─── D-pad focus trap ─────────────────────────────────────────────────────
        // Issue #16: on a television our screens cover the page, but Jellyfin's own
        // navigation is still listening on document and still sees every element behind
        // them. Pressing a direction moved focus into the home screen underneath, leaving
        // the remote controlling a page nobody could see.
        //
        // `inert` would be the tidy answer and is not an option — the TV browsers this
        // has to work on predate it. So directions are taken at the capture phase, before
        // Jellyfin's handlers run, and resolved against our own elements.
        //
        // The listeners are bound once and stay bound. They resolve the active surface on
        // every event and return immediately when there is none, so the trap covers every
        // Homestead screen without anyone having to remember to arm it, and stops applying
        // the instant the last one leaves the DOM. Lifecycle bookkeeping is what leaks.

        /// Selector for the surfaces we trap focus inside: the gate overlay and any of our
        /// own dialogs (confirm, alert, crop, panic), all of which sit above the page.
        /// Every dialog gets this class as it is built. It replaced
        /// `[id^="profiles-"][id$="-dialog"]`, which is two unqualified attribute
        /// selectors: the engine cannot use an index for either, so resolving them meant
        /// walking every element in the document — and this runs on every keydown and
        /// focusin *in the whole application*, so typing in Jellyfin's own search box
        /// walked the page once per keystroke.
        ///
        /// A class keeps the property that made the id pattern attractive: it travels with
        /// the element, so removing the dialog removes it from the set with no bookkeeping
        /// to get wrong. See the note above about lifecycle bookkeeping being what leaks.
        TRAP_SURFACE_CLASS: 'jpf-trap-surface',

        TRAP_SURFACE_SELECTOR: '#profiles-gate-overlay, .jpf-trap-surface',

        /// The surface the remote should currently be confined to, or null when Homestead
        /// has nothing on screen. Dialogs render above the gate, and the last one in the
        /// DOM is the topmost, so document order picks the right one.
        _activeTrapSurface: function () {
            // Class first, id second. Dialogs render above the gate, so the last dialog in
            // document order is the topmost surface; with none open, the gate is. On the
            // far more common path — nothing of ours on screen — this is one class-index
            // lookup that comes back empty, where it used to be a full document walk on
            // every keystroke anywhere in the application.
            //
            // The answer is identical to the querySelectorAll version it replaces,
            // including the case that looks like an oversight: a topmost surface that has
            // already detached disarms the trap rather than falling back to the gate
            // underneath. That is existing behaviour with a test on it, and this change is
            // about how the surface is found, not about what counts as one.
            const dialogs = document.getElementsByClassName(this.TRAP_SURFACE_CLASS);
            const last = dialogs.length
                ? dialogs[dialogs.length - 1]
                : document.getElementById('profiles-gate-overlay');
            if (!last) return null;

            // A dialog mid-fade still counts; one already detached does not.
            return last.isConnected === false ? null : last;
        },

        /// Everything inside a surface a remote can land on. Hidden elements are left out:
        /// the overlay swaps between a grid and a form, and the old one lingers.
        ///
        /// The offsetParent read below was flagged as forcing layout once per element
        /// inside a focus handler. It does not: layout is invalidated by writes, and this
        /// filter only reads, so the whole loop costs one layout however many controls a
        /// surface has. Spatial navigation needs geometry anyway.
        ///
        /// `checkVisibility()` is the tidy replacement and is **not an option here**. It
        /// needs Chrome 105; the TVs this has to work on are Chrome 68 (webOS 5) and
        /// Chrome 76 (Tizen 6.0), so it would throw on exactly the devices the focus trap
        /// exists for — and a remote is the one input with no way to escape a broken trap.
        _overlayFocusables: function (root) {
            return Array.prototype.filter.call(
                root.querySelectorAll('button, input, select, textarea, a[href], [tabindex]:not([tabindex="-1"])'),
                el => !el.disabled && el.offsetParent !== null
            );
        },

        /// True for a control that binds the arrow keys to something other than moving
        /// between controls — the crop view pans the picture with them. Those keys are left
        /// alone there; the trap still keeps focus from escaping the surface.
        _ownsArrowKeys: function (node) {
            if (!node) return false;
            if (node.closest) return !!node.closest('[data-profiles-own-keys="1"]');
            return node.getAttribute && node.getAttribute('data-profiles-own-keys') === '1';
        },

        /// Steps one screen back from `surface`, or absorbs the press when there is nowhere
        /// to go. Every sub-screen carries a Back or Cancel control already, so this clicks
        /// the one it finds rather than duplicating each screen's teardown.
        ///
        /// Doing nothing is the right answer on the picker itself: it is a required choice,
        /// and on a TV the alternative is closing the whole app mid-selection.
        _dismissSurface: function (surface) {
            const back = surface.querySelector(
                '#profiles-crop-cancel, #profiles-panic-cancel, #dialog-cancel-btn, #dialog-close-btn, ' +
                '#pin-cancel-btn, #master-pin-cancel-btn, #create-cancel-btn, #edit-cancel-btn, ' +
                '#homestead-back-btn, #switcher-mode-back-btn, #settings-back-btn, #profiles-resume-btn'
            );
            if (back) back.click();
        },

        /// Moves focus one step through the surface in document order, wrapping at both
        /// ends. This is what Tab means; geometry is for the direction keys.
        _stepOverlayFocus: function (root, delta) {
            const items = this._overlayFocusables(root);
            if (!items.length) return;
            const at = items.indexOf(document.activeElement);
            const next = at < 0
                ? (delta > 0 ? 0 : items.length - 1)
                : (at + delta + items.length) % items.length;
            this._focusVisibly(items[next]);
        },

        /// Focuses a control and brings it into view.
        ///
        /// The profile forms are taller than a television screen, so Save and Cancel sit
        /// below the fold. Focus alone moved to them without scrolling on the TV clients,
        /// which reads as the remote having stopped responding.
        _focusVisibly: function (el) {
            if (!el) return;
            el.focus();
            try {
                const r = el.getBoundingClientRect();
                const h = window.innerHeight || document.documentElement.clientHeight;
                // Only scroll when it is actually out of the viewport — an unconditional
                // scrollIntoView jerks the picker around on every arrow press.
                // The boolean form scrolls like { block: 'nearest' } for an element out of
                // view on one side; the options object is Chromium 61 and reads as `true`
                // before that.
                if (r.top < 0 || r.bottom > h) {
                    el.scrollIntoView(r.top < 0);
                }
            } catch (e) { /* no layout information — focus alone will do */ }
        },

        /// Nearest focusable in a direction. Movement across the axis is penalised so a
        /// grid walks along its row instead of cutting diagonally to a closer card.
        _moveOverlayFocus: function (root, dir) {
            const items = this._overlayFocusables(root);
            if (!items.length) return;

            const current = (document.activeElement && root.contains(document.activeElement))
                ? document.activeElement : null;
            if (!current) { this._focusVisibly(items[0]); return; }

            const from = current.getBoundingClientRect();
            const fx = from.left + from.width / 2;
            const fy = from.top + from.height / 2;
            const horizontal = (dir === 'left' || dir === 'right');

            let best = null, bestScore = Infinity;
            items.forEach(el => {
                if (el === current) return;
                const r = el.getBoundingClientRect();
                const dx = (r.left + r.width / 2) - fx;
                const dy = (r.top + r.height / 2) - fy;
                if (dir === 'left'  && dx > -1) return;
                if (dir === 'right' && dx <  1) return;
                if (dir === 'up'    && dy > -1) return;
                if (dir === 'down'  && dy <  1) return;

                const along  = horizontal ? Math.abs(dx) : Math.abs(dy);
                const across = horizontal ? Math.abs(dy) : Math.abs(dx);
                const score = along + across * 3;
                if (score < bestScore) { bestScore = score; best = el; }
            });

            if (best) this._focusVisibly(best);
        },

        _bindOverlayFocusTrap: function () {
            if (this._overlayTrap) return;

            // e.key is missing on some older TV browsers, so keyCode is the fallback.
            const dirOf = (e) => {
                switch (e.key) {
                    case 'ArrowLeft':  case 'Left':  return 'left';
                    case 'ArrowRight': case 'Right': return 'right';
                    case 'ArrowUp':    case 'Up':    return 'up';
                    case 'ArrowDown':  case 'Down':  return 'down';
                }
                switch (e.keyCode) {
                    case 37: return 'left';
                    case 38: return 'up';
                    case 39: return 'right';
                    case 40: return 'down';
                }
                return null;
            };

            const onKeyDown = (e) => {
                const surface = this._activeTrapSurface();
                if (!surface) return;
                // Never swallow a shortcut — Ctrl+Shift+B has to keep working from here.
                if (e.ctrlKey || e.altKey || e.metaKey) return;

                // The TV Back/Return key. Samsung sends 10009, LG sends 461, and neither is
                // a key the page gets a second chance at: unhandled, Tizen puts up its
                // "exit application?" prompt behind our overlay, where it cannot be read or
                // dismissed. While a Homestead screen is up, Back belongs to that screen.
                if (e.keyCode === 10009 || e.keyCode === 461 || e.key === 'XF86Back') {
                    e.preventDefault();
                    e.stopPropagation();
                    this._dismissSurface(surface);
                    return;
                }

                // 1.1.3: Escape on Who's Watching opened from Switch profile does
                // what its Cancel does. Only where that Cancel is on screen (the grid): the forms'
                // own controls and a dialog over the overlay keep their Escape, and the startup
                // gate has no Cancel, so nothing happens there.
                if (e.key === 'Escape' || e.key === 'Esc' || e.keyCode === 27) {
                    const cancel = surface.id === 'profiles-gate-overlay' && typeof surface.querySelector === 'function'
                        ? surface.querySelector('#profiles-resume-btn') : null;
                    if (cancel) {
                        e.preventDefault();
                        e.stopPropagation();
                        cancel.click();
                        return;
                    }
                }

                // An event dispatched at `window` has no element target, and contains()
                // wants a node. Treat it as outside: the direction keys still move, and
                // _moveOverlayFocus enters at the first control when the active element is
                // not in the surface, which is the right first press.
                const inside = !!(e.target && e.target.nodeType && surface.contains(e.target));
                const dir = dirOf(e);

                if (dir) {
                    // The crop view pans with the arrows. Ownership is declared on that
                    // element rather than the whole dialog, so the buttons beside it stay
                    // reachable — a remote has no Tab key to escape with otherwise.
                    if (inside && this._ownsArrowKeys(e.target)) return;

                    const tag = (e.target.tagName || '').toLowerCase();
                    if (inside) {
                        // Left/right belong to the caret while typing a PIN or a name.
                        if ((tag === 'input' || tag === 'textarea') && (dir === 'left' || dir === 'right')) return;
                        // Up/down change the value of a dropdown, which is what a remote
                        // expects. Left/right stay ours, so there is still a way off it.
                        if (tag === 'select' && (dir === 'up' || dir === 'down')) return;
                    }
                    e.preventDefault();
                    e.stopPropagation();
                    this._moveOverlayFocus(surface, dir);
                    return;
                }

                if (e.key === 'Tab' || e.keyCode === 9) {
                    // Tab follows document order, not geometry. Routing it through the
                    // spatial search meant it did nothing at all in a stacked form, where
                    // every candidate is directly above or below rather than beside.
                    e.preventDefault();
                    e.stopPropagation();
                    this._stepOverlayFocus(surface, e.shiftKey ? -1 : 1);
                    return;
                }

                // A select landing on the page behind would act on something invisible.
                // Inside the surface it is left alone: that is how our own buttons fire.
                const isSelect = e.key === 'Enter' || e.key === ' ' || e.keyCode === 13;
                if (isSelect && !inside) {
                    e.preventDefault();
                    e.stopPropagation();
                    const items = this._overlayFocusables(surface);
                    if (items.length) items[0].focus();
                }
            };

            // Second line of defence: whatever moved focus out, take it back. Membership is
            // tested against any surface rather than the topmost one, so focus returning to
            // the gate under a dialog that is still fading out is left where it belongs.
            //
            // Two guards, and both are here because this handler fought another focus trap
            // to a standstill. MUI's Modal enforces focus back inside itself exactly the
            // way this does, so with Jellyfin's account menu still open the two handlers
            // bounced focus between them: 134 focus() calls and a RangeError, our onFocusIn
            // and MUI's contain() alternating the whole way down the stack. From the
            // household's side, every text box and dropdown in the profile form was dead
            // and the page jumped to the top — items[0] being the first field in the form.
            const onFocusIn = (e) => {
                // 1. Never re-enter. focus() dispatches focusin synchronously, so without
                //    this the handler calls itself through its own reclaim.
                if (this._reclaimingFocus) return;

                const surface = this._activeTrapSurface();
                if (!surface) return;
                if (e.target && e.target.closest && e.target.closest(this.TRAP_SURFACE_SELECTOR)) return;
                if (e.target === document.body || e.target === document.documentElement) return;

                // 2. Stop fighting. A reclaim that is immediately undone means something
                //    else is also enforcing focus, and whoever gives up last wins nothing —
                //    the loop only ends in a stack overflow. Standing down leaves focus
                //    where the other trap wants it, which is at least a usable state, and
                //    is the correct outcome anyway: the other trap belongs to something
                //    rendered above us.
                const now = Date.now();
                if (this._focusStandDownUntil && now < this._focusStandDownUntil) return;

                this._focusReclaims = (now - (this._focusReclaimAt || 0) < 1000)
                    ? (this._focusReclaims || 0) + 1
                    : 1;
                this._focusReclaimAt = now;
                if (this._focusReclaims > 4) {
                    this._focusStandDownUntil = now + 5000;
                    console.warn('Homestead: another focus trap is active; standing down '
                        + 'rather than fighting it for focus.');
                    return;
                }

                const items = this._overlayFocusables(surface);
                if (!items.length) return;
                this._reclaimingFocus = true;
                try {
                    items[0].focus();
                } finally {
                    this._reclaimingFocus = false;
                }
            };

            // On `window`, and in the capture phase. Both halves of that matter, and the
            // second time #16 was reported it was because of the first.
            //
            // jellyfin-web binds its own remote navigation with
            // `window.addEventListener('keydown', ...)` — no capture — in
            // scripts/keyboardNavigation.js, and it bails on `e.defaultPrevented`. So for
            // any key event that travels through the document we are ahead of it either
            // way. What document-level capture does NOT see is an event dispatched at
            // `window` itself: its propagation path is `window` alone, so a document
            // listener is never on it while upstream's window listener is. Television
            // webviews do dispatch remote keys that way.
            //
            // When that happens the arrows belong to upstream's focusManager, and its
            // focusable set is INPUT/TEXTAREA/SELECT/BUTTON/A plus `.focusable` — it does
            // not look at [tabindex] at all. A profile card is a div with tabindex="0", so
            // the grid is invisible to it and our two footer buttons are not: every arrow
            // press lands on Manage Profiles and no profile can be reached. That is
            // exactly how it was reported. The cards carry `focusable` now as well, so
            // both ends of this are covered.
            //
            // Window capture is first on the path for everything else too, so this is a
            // superset of what it replaces, not a trade.
            window.addEventListener('keydown', onKeyDown, true);
            window.addEventListener('focusin', onFocusIn, true);
            this._overlayTrap = { onKeyDown: onKeyDown, onFocusIn: onFocusIn };
        },

        _releaseOverlayFocusTrap: function () {
            if (!this._overlayTrap) return;
            window.removeEventListener('keydown', this._overlayTrap.onKeyDown, true);
            window.removeEventListener('focusin', this._overlayTrap.onFocusIn, true);
            this._overlayTrap = null;
        },

        removeProfileOverlay: function () {
            const overlay = document.getElementById('profiles-gate-overlay');
            if (overlay) overlay.remove();
            this._switcherOpen = false;

            // Reopening the gate should re-read the server; caching only spans one
            // session so a library added elsewhere shows up next time.
            this.clearSharedFormData();

            // Tearing down the overlay must also drop the form listeners it owned.
            this.clearManagedDocumentListeners();

            // Re-enable scrolling
            document.body.classList.remove('profiles-no-scroll');
            document.documentElement.classList.remove('profiles-no-scroll');

            const skinHeader = document.querySelector('.skinHeader');
            if (skinHeader) skinHeader.style.display = '';

            // Note: view-home blur no longer applied (removed in v1.0.14)

            // 1.1.11: back in a profile session, the kept main session is locked again.
            this._relockMainSession();
        },

        /// 1.1.11 (the owner's option a): the server locks this browser's kept
        /// main-account session when a profile is opened from it, and the household PIN typed on
        /// Who's Watching unlocks it for a while (Manage Profiles). Whenever a profile is the
        /// session in use again (Who's Watching closed, a page loaded), it is locked again. Not
        /// while the main account is the session in use, not in "Change <name>'s settings" (Done
        /// goes back to the main session without a PIN), and not while a switch reloads the page.
        _relockMainSession: function () {
            if (this._reloading || this.managedSession()) return;
            const main = this._readMainToken();
            if (!main || !main.token) return;
            let current = '';
            try { current = this.normalizeGuid(ApiClient.getCurrentUserId() || ''); } catch (e) { return; }
            if (!current || current === this.normalizeGuid(main.userId) || !this.isProfileSessionActive()) return;
            // 1.1.13: the household PIN typed for Manage Profiles goes with the unlock: next time,
            // Manage Profiles asks for it again (and so unlocks again) instead of sending requests
            // the locked session can't make.
            this.masterPin = null;
            this.isManageMode = false;
            try {
                fetch(ApiClient.getUrl('plugins/homestead/lock'), { method: 'POST', headers: this.getAuthHeaders(main.token), keepalive: true })
                    .catch(() => { /* the server locks it at the next profile switch anyway */ });
            } catch (e) { /* no fetch */ }
        },

        /// Once per page: a page loaded in a profile session (a reload after the household PIN
        /// unlocked the kept main session) locks it again.
        _relockOnLoad: function () {
            if (this._relockedOnLoad) return;
            // 1.1.13: not on the page Done reloads into from "Change <name>'s settings": it lands
            // on Edit Profile with the household PIN still in its unlocked window (the first Save
            // asks for the PIN again). Closing Manage Profiles locks it, as always.
            try {
                if (sessionStorage.getItem(this.MANAGED_RETURN_KEY)) { this._relockedOnLoad = true; return; }
            } catch (e) { /* blocked */ }
            let current = '';
            try { current = (typeof ApiClient !== 'undefined' && ApiClient) ? ApiClient.getCurrentUserId() : ''; } catch (e) { return; }
            if (!current) return;
            this._relockedOnLoad = true;
            this._relockMainSession();
        },

        // ─── Inactivity Lockout Timer ─────────────────────────────────────────────

        // Called on page load when an active profile session already exists.
        // Fetches /list (using the master token) to find the active profile's
        // lockout setting, then arms the inactivity timer.
        initLockoutTimer: function () {
            if (!this.isProfileSessionActive()) return;

            const masterState = this.readMasterState();
            if (!masterState || !masterState.token) return;

            const apiClient = ApiClient;
            if (!apiClient) return;

            const currentUserId = typeof apiClient.getCurrentUserId === 'function'
                ? apiClient.getCurrentUserId() : null;
            if (!currentUserId) return;

            const url = apiClient.getUrl('plugins/homestead/list');
            fetch(url, { headers: this.getAuthHeaders(masterState.token) })
            .then(res => { if (!res.ok) throw new Error('fail'); return res.json(); })
            .then(profiles => {
                const active = (profiles || []).find(p => {
                    const id = p.profileUserId || p.ProfileUserId;
                    return this.normalizeGuid(id) === this.normalizeGuid(currentUserId);
                });
                if (!active) return;
                const requiresPin = active.requiresPin !== undefined ? active.requiresPin : active.RequiresPin;
                if (!requiresPin) return; // No PIN = no lockout
                const minutes = active.lockoutMinutes !== undefined ? active.lockoutMinutes
                    : (active.LockoutMinutes !== undefined ? active.LockoutMinutes : 5);
                if (minutes > 0) this.startInactivityTimer(minutes);
            })
            .catch(() => { /* silent — lockout timer is best-effort */ });
        },

        isMediaPlaying: function () {
            const mediaElements = document.querySelectorAll('video, audio');
            for (let i = 0; i < mediaElements.length; i++) {
                const media = mediaElements[i];
                if (media && !media.paused && !media.ended && media.currentTime > 0) {
                    return true;
                }
            }
            return false;
        },

        // Arms the inactivity timer. Resets on any user interaction.
        // Any device event (mouse, keyboard, touch, pointer, scroll) counts as activity,
        // making this safe for TV remotes, magic remotes, game pads, and touchscreens.
        startInactivityTimer: function (minutes) {
            this.stopInactivityTimer();
            const ms = minutes * 60 * 1000;
            const events = [
                'mousemove', 'mousedown', 'keydown',
                'touchstart', 'scroll', 'wheel', 'click',
                'pointermove', 'pointerdown'  // covers LG Magic Remote and pointer-based TV inputs
            ];

            const checkAndLock = () => {
                if (this.isMediaPlaying()) {
                    // Defer lockout by 1 minute if media is actively playing
                    this.inactivityTimer = setTimeout(checkAndLock, 60 * 1000);
                } else {
                    this.lockActiveProfile();
                }
            };

            const resetTimer = () => {
                clearTimeout(this.inactivityTimer);
                this.inactivityTimer = setTimeout(checkAndLock, ms);
            };

            events.forEach(ev => document.addEventListener(ev, resetTimer, { passive: true }));
            this.inactivityEventHandlers = { resetTimer, events };
            resetTimer(); // Arm immediately
        },

        stopInactivityTimer: function () {
            clearTimeout(this.inactivityTimer);
            this.inactivityTimer = null;
            if (this.inactivityEventHandlers) {
                const { resetTimer, events } = this.inactivityEventHandlers;
                events.forEach(ev => document.removeEventListener(ev, resetTimer));
                this.inactivityEventHandlers = null;
            }
        },

        // Called when the inactivity timer fires. Clears the active session,
        // restores master credentials, then shows the profile selector.
        //
        // It used to restore the master's credentials here, which made the lock the least
        // secure moment in the product: the device went from a restricted profile to the
        // master account, with only the picker drawn over it. The profile's own session is
        // kept instead; getting back into it — or into anything else — goes through the
        // gate, and the server asks for the PIN.
        // ── Away for 4 hours (owner decision, 7 Dec; parity item 1) ────────────────────
        // As in the Starkfin apps (InactivityPolicy): Who's Watching comes back after 4
        // hours away, for every profile and the main account, never while something is
        // playing. The per-profile idle lock for PIN profiles (lockoutMinutes) stays on top.
        // "Away" is no input on this browser's Jellyfin pages; playing counts as activity.
        // Checked when a page loads, when it becomes visible again, and on the first input
        // after a long gap; never from the route poll.
        AWAY_MS: 4 * 60 * 60 * 1000,
        _awayKey: 'jellyfin_profiles_last_active',

        _readLastActive: function () {
            try { return parseInt(localStorage.getItem(this._awayKey) || '0', 10) || 0; } catch (e) { return 0; }
        },

        _noteActivity: function (force) {
            const now = Date.now();
            if (!force && now - (this._lastNoted || 0) < 60000) return;
            const last = this._readLastActive();
            if (!force && last && now - last > this.AWAY_MS && this._checkAway(now)) return;
            this._lastNoted = now;
            try { localStorage.setItem(this._awayKey, String(now)); } catch (e) { /* blocked */ }
        },

        /// True when it raised Who's Watching.
        _checkAway: function (now) {
            now = now || Date.now();
            const last = this._readLastActive();
            if (!last || now - last <= this.AWAY_MS) return false;
            if (this.isMediaPlaying()) { this._noteActivity(true); return false; }
            if (this._panicDisabled || document.getElementById('profiles-gate-overlay')) return false;
            let signedIn = false;
            try { signedIn = !!(typeof ApiClient !== 'undefined' && ApiClient && ApiClient.accessToken() && ApiClient.getCurrentUserId()); } catch (e) { /* no client */ }
            // 1.1.10: every route but signing in and choosing a server, by its
            // exact name (it skipped the dashboard, plugin pages and any address merely containing one of those words).
            if (!signedIn || !this.readMasterState() || this._isGateExemptRoute()) return false;
            this._noteActivity(true);
            this.lockActiveProfile();
            return true;
        },

        _bindAwayCheck: function () {
            if (this._awayBound || typeof document === 'undefined' || !document.addEventListener) return;
            this._awayBound = true;
            const note = () => this._noteActivity(false);
            ['pointerdown', 'keydown', 'touchstart', 'wheel'].forEach(type =>
                document.addEventListener(type, note, { capture: true, passive: true }));
            // Media events don't bubble, but they reach a capture listener: playing is activity.
            document.addEventListener('timeupdate', note, true);
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState === 'visible') this._checkAway();
                else this._noteActivity(true);
            });
            // A page load after a long time away. After the startup checks have run.
            setTimeout(() => { if (!this._checkAway()) this._noteActivity(true); }, 2500);
        },

        lockActiveProfile: function () {
            this.stopInactivityTimer();
            this.clearProfileSession();
            this.interceptHomeAndShowProfiles();
        },

        renderOverlayContent: function (overlay, profiles) {
            // Claims the screen so a form still loading in the background does not
            // draw itself over the grid when it finally returns.
            this.beginNavigation();

            // Homestead: signed in as a profile, the server opens
            // nothing but that profile again. The picker offers exactly that ("continue as
            // me", with its PIN if it has one) and "Sign in to the main account"; no other
            // tiles, no Manage Profiles, no Settings.
            const allProfiles = profiles;
            const profileSession = (profiles || []).some(p => p.canOpen === false);
            if (profileSession) {
                profiles = profiles.filter(p => p.canOpen !== false);
                this.isManageMode = false;
            }

            const title = this.isManageMode ? t('gate.manageProfiles') : t('gate.whosWatching');
            const manageBtnText = this.isManageMode ? t('common.done') : t('gate.manageProfiles');

            const masterProfile = allProfiles.find(p => p.isMaster && !p.isHomestead);
            // Before readMasterState below, which decides which group is "yours".
            this._syncMasterFromProfiles(masterProfile);
            const maxSubProfiles = masterProfile ? masterProfile.maxSubProfiles : 5;
            const subProfileCount = profiles.filter(p => !p.isMaster && !p.isHomestead).length;
            const atLimit = subProfileCount >= maxSubProfiles;

            const masterState = this.readMasterState();
            const localMasterId = masterState ? this.normalizeGuid(masterState.masterUserId) : '';

            // Same condition the two settings tiles used, so Settings shows up in exactly
            // the cases they used to.
            const hasLocalMaster = profiles.some(p => p.isMaster && !p.isHomestead);

            // Group profiles by masterUserId
            const grouped = {};
            for (const p of profiles) {
                const key = this.normalizeGuid(p.masterUserId || (p.isHomestead ? '' : localMasterId));
                if (!grouped[key]) {
                    grouped[key] = [];
                }
                grouped[key].push(p);
            }

            // Order groups so local home is first, then rest alphabetical by master user name
            const groupKeys = Object.keys(grouped);
            groupKeys.sort((a, b) => {
                if (a === localMasterId) return -1;
                if (b === localMasterId) return 1;
                const masterA = grouped[a].find(p => p.isMaster);
                const masterB = grouped[b].find(p => p.isMaster);
                const nameA = masterA ? masterA.profileName.toLowerCase() : '';
                const nameB = masterB ? masterB.profileName.toLowerCase() : '';
                return nameA.localeCompare(nameB);
            });

            // The signed-in Jellyfin user IS the active profile — switching signs in as
            // that profile's own account. The gate never said which one that was, and the
            // avatar-colour rings made it look as though it did.
            //
            // But ApiClient is not the authority when the picker was opened from the header
            // bubble. handleBubbleClick puts the *master's* credentials back before listing,
            // because a sub-profile's token cannot see its siblings — so by the time this
            // renders, getCurrentUserId() is the master on every platform, and the badge
            // sat on the master's card however long you had been using a profile. Reported
            // as "the switcher says I am signed in as my main profile"; it is this, not a
            // switch that failed. _resumeState is the profile that was active a moment ago
            // and is what the badge means, so it wins when it is set.
            const resumed = this._resumeState && !this._resumeState.closeOnly
                ? this._resumeState.userId
                : null;
            const signedInId = resumed
                ? this.normalizeGuid(resumed)
                : ((typeof ApiClient.getCurrentUserId === 'function')
                    ? this.normalizeGuid(ApiClient.getCurrentUserId())
                    : '');

            // `focusable` is jellyfin-web's own hook, not ours — see focusManager.js,
            // whose focusable set is INPUT/TEXTAREA/SELECT/BUTTON/A plus that class, and
            // which never looks at [tabindex]. Without it a profile card does not exist as
            // far as upstream's remote navigation is concerned, so any moment our own trap
            // does not get the key event leaves the whole grid unreachable and only the
            // footer buttons focusable. That is issue #16's second report, word for word:
            // "if I move off the top left one, it goes to manage profiles".
            // The picture is a circle with the name under it, as in Starkfin. Small round
            // badges sit on its edge: a lock for a profile with a PIN, and in Manage Profiles
            // a pencil (the lock then moves to the other side).
            const renderCard = (p) => {
                const current = signedInId && this.normalizeGuid(p.profileUserId) === signedInId;
                const cutOut = p.profileImage && p.transparentAvatar;
                return `
                <div class="profile-card focusable ${this.isManageMode ? 'manage-mode' : ''}${current ? ' is-current' : ''}${
                    p.requiresPin ? ' has-pin' : ''
                }" data-id="${escapeHtml(String(p.profileUserId))}" data-pin="${p.requiresPin === true}" tabindex="0"${current ? ' aria-current="true"' : ''}>
                    <div class="profile-avatar-container">
                        <div class="profile-avatar${cutOut ? ' is-transparent' : ''}" style="${this.avatarFaceStyle(p.avatarColor, cutOut)}">
                            ${avatarInner(p.profileImage, p.avatarInitial, /* useThumb */ true)}
                        </div>
                        ${p.requiresPin ? `
                        <div class="profile-badge profile-lock-indicator" aria-hidden="true">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round">
                                <rect x="4" y="11" width="16" height="10" rx="2" ry="2"></rect>
                                <path d="M8 11V7a4 4 0 0 1 8 0v4"></path>
                            </svg>
                        </div>
                        ` : ''}
                        ${this.isManageMode ? `
                        <div class="profile-badge profile-edit-indicator" aria-hidden="true">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round">
                                <path d="M12 20h9"></path>
                                <path d="M16.5 3.5a2.121 2.121 0 0 1 3 3L7 19l-4 1 1-4L16.5 3.5z"></path>
                            </svg>
                        </div>
                        ` : ''}
                    </div>
                    <div class="profile-name">
                        <span>${escapeHtml(p.profileName)}</span>
                        ${current ? `<span class="profile-current-badge">${t('gate.signedIn')}</span>` : ''}
                        ${this.isManageMode ? `
                            <span class="profile-pin-badge ${p.requiresPin ? 'locked' : 'unlocked'}">
                                ${p.requiresPin ? t('gate.pinProtected') : t('gate.noPin')}
                            </span>
                        ` : ''}
                    </div>
                </div>
            `;
            };

            // Add profile: a round "+" at the end of the household's row, on Who's Watching
            // as well as in Manage Profiles, for the one who may add profiles: the main
            // account, signed in as itself, under its limit. Outside Manage Profiles it asks
            // for the main account's PIN first when it has one, as Manage Profiles does.
            const canAdd = !profileSession && hasLocalMaster && !atLimit && this.canActAsMain() && !this._isAdminOutsideHousehold();
            const addCard = `
                <div class="profile-card action-add-profile focusable" tabindex="0" role="button">
                    <div class="profile-avatar-container">
                        <div class="profile-avatar add-avatar" aria-hidden="true">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round"><path d="M12 5v14M5 12h14"></path></svg>
                        </div>
                    </div>
                    <div class="profile-name">${t('gate.addProfile')}</div>
                </div>
            `;

            let sectionsHtml = '';
            for (const k of groupKeys) {
                const groupProfiles = grouped[k];
                const isLocalGroup = (k === localMasterId);

                // No heading for your own household: the title and the household's name
                // under it say whose it is. A household that isn't the account's own
                // keeps a small heading with its main account's name.
                let headerTitle = '';
                if (!isLocalGroup) {
                    const masterProfileForGroup = groupProfiles.find(p => p.isMaster);
                    const groupName = masterProfileForGroup ? escapeHtml(masterProfileForGroup.profileName) : t('gate.guest');
                    headerTitle = t('gate.homesteadOf', { name: groupName });
                }

                let cardsHtml = groupProfiles.map(p => renderCard(p)).join('');

                if (isLocalGroup) {
                    // Settings used to sit here, as two cards in the same row as people.
                    // They are not profiles, and live behind Settings in Manage Profiles.
                    if (this.isManageMode && atLimit && !profileSession) {
                        cardsHtml += `
                            <div class="profiles-limit-notice">${t('gate.limitReached', { count: subProfileCount, max: maxSubProfiles })}</div>
                        `;
                    } else if (canAdd) {
                        cardsHtml += addCard;
                    }
                }

                sectionsHtml += `
                    <div class="profiles-home-section">
                        ${headerTitle ? `
                        <div class="profiles-home-header">
                            <span class="profiles-home-title">${headerTitle}</span>
                        </div>` : ''}
                        <div class="profiles-grid">
                            ${cardsHtml}
                        </div>
                    </div>
                `;
            }

            // The household's name, small, under the title: the main account's name.
            const householdName = masterProfile ? masterProfile.profileName : '';
            overlay.innerHTML = `
                <div class="profiles-modal-content jpf-gate anim-fade-in${groupKeys.length === 1 ? ' jpf-one-home' : ''}">
                    <h1 class="profiles-title">${title}</h1>
                    ${householdName ? `<p class="profiles-household">${escapeHtml(householdName)}</p>` : ''}
                    ${sectionsHtml}
                    <div class="profiles-footer">
                        ${profileSession
                            ? `<button id="profiles-main-signin-btn" class="profiles-btn btn-secondary">${t('gate.signInMain')}</button>`
                            : (this.canActAsMain() || this.isManageMode
                                ? `<button id="profiles-toggle-manage-btn" class="profiles-btn btn-secondary">${manageBtnText}</button>`
                                : '')}
                        ${!profileSession && this.isManageMode && hasLocalMaster
                            ? `<button id="profiles-settings-btn" class="profiles-btn btn-secondary">${t('common.settings')}</button>`
                            : ''}
                        ${!profileSession && this.isManageMode && masterProfile && masterProfile.isAdministrator
                            ? `<p class="jpf-admin-note" id="profiles-admin-note">${t('admin.noProfiles')}</p>`
                            : ''}
                        ${this._resumeState && !this.isManageMode
                            ? `<button id="profiles-resume-btn" class="profiles-btn btn-secondary">${t('common.cancel')}</button>`
                            : ''}
                    </div>
                    <!-- Deliberately plain and dim. It has to be reachable by D-pad, because
                         a TV has no keyboard shortcut, and this screen is exactly where
                         someone locked out by a broken switcher would be standing.
                         Hidden until the server confirms a code is configured. -->
                    <button id="profiles-panic-link" class="profiles-panic-link" tabindex="0" style="display: none;">${t('gate.cantGetPast')}</button>
                </div>
            `;

            this.attachOverlayInteractions(overlay, profileSession ? allProfiles : profiles);
            this.fitGateToScreen(overlay);
            this._openLandingEdit(allProfiles);
        },

        /// Shrinks the profile tiles, only as far as needed, until the whole gate fits on
        /// the screen without scrolling (issue #31).
        ///
        /// The tiles were a fixed size per device class — 280px on a television — so four
        /// profiles on a 1080p set ran 247px past the bottom, and a remote had to scroll to
        /// reach half the household. Two profiles still get the full size; more get smaller.
        ///
        /// Measured rather than calculated. How many tiles share a row depends on the names
        /// under them, the sections a linked Homestead adds, manage mode's extra controls and
        /// the theme's fonts, and a formula would have to know all of that. Instead the
        /// tile size is a custom property, and this halves the gap between "fits" and
        /// "too big" a few times, reading the overlay's scroll height after each try. Only
        /// ever runs when the gate is drawn or the window is resized — never on the route
        /// poll, which is why it is not called from checkRoute.
        ///
        /// Below the floor it stops shrinking and lets the gate scroll: on a phone with
        /// nine profiles, scrolling is better than tiles too small to read.
        fitGateToScreen: function (overlay) {
            if (!overlay || !overlay.querySelector) return;

            // A television rotating its UI, a desktop window being resized: fit again. Bound
            // once, and finds whatever gate is on screen when it fires.
            if (!this._gateResizeBound && typeof window !== 'undefined' && window.addEventListener) {
                this._gateResizeBound = true;
                let pending = null;
                window.addEventListener('resize', () => {
                    if (pending) clearTimeout(pending);
                    pending = setTimeout(() => {
                        pending = null;
                        const open = document.getElementById('profiles-gate-overlay');
                        if (open && open.querySelector('.profiles-grid')) this.fitGateToScreen(open);
                    }, 150);
                });
            }

            // The class and the size go on the gate's own content, not on the overlay. The
            // PIN, create and settings screens are drawn into the same overlay and share
            // .profiles-title; a class left on the overlay would carry over to them. On the
            // content it is replaced along with the markup it was measured for.
            const grid = overlay.querySelector('.profiles-grid');
            const content = grid && grid.closest('.profiles-modal-content');
            if (!content) return;
            const fits = () => overlay.scrollHeight <= overlay.clientHeight + 1;

            content.classList.remove('jpf-fitted');
            content.style.removeProperty('--jpf-tile');
            if (fits()) return;

            const sample = grid.querySelector('.profile-avatar-container');
            if (!sample) return;
            const natural = Math.round(sample.getBoundingClientRect().width);
            if (!natural) return;

            const isTv = document.documentElement.classList.contains('jpf-tv');
            const floor = Math.min(natural, isTv ? 120 : 88);
            const tryTile = (px) => { content.style.setProperty('--jpf-tile', px + 'px'); return fits(); };

            content.classList.add('jpf-fitted');
            let lo = floor;
            let hi = natural;
            if (!tryTile(lo)) return;             // already at the floor; leave it scrolling
            for (let i = 0; i < 8 && hi - lo > 2; i++) {
                const mid = Math.floor((lo + hi) / 2);
                if (tryTile(mid)) lo = mid; else hi = mid;
            }
            tryTile(lo);
        },

        attachOverlayInteractions: function (overlay, profiles) {
            // Support D-pad Enter/Space selection on focused profile cards
            overlay.addEventListener('keydown', (e) => {
                if ((e.key === 'Enter' || e.key === ' ') && e.target.classList.contains('profile-card')) {
                    // Prevent accidental selection from propagated keydown events during login
                    if (Date.now() - (this._overlayMountTime || 0) < 350) {
                        e.preventDefault();
                        return;
                    }
                    e.preventDefault();
                    e.target.click();
                }
            });

            // Card selection logic
            overlay.querySelectorAll('.profile-card:not(.action-add-profile)').forEach(card => {
                card.addEventListener('click', (e) => {
                    e.stopPropagation();
                    if (this._switchLock) return;
                    const profileId = card.getAttribute('data-id');
                    const profile = profiles.find(p => this.normalizeGuid(p.profileUserId) === this.normalizeGuid(profileId));
                    if (!profile) return;

                    if (this.isManageMode) {
                        this.showEditProfileModal(profile);
                    } else {
                        if (profile.requiresPin) {
                            this.promptPinEntry(profileId);
                        } else {
                            this.executeProfileSwitch(profileId, null);
                        }
                    }
                });
            });

            // "Add Profile" action
            const addCard = overlay.querySelector('.action-add-profile');
            if (addCard) {
                addCard.addEventListener('click', () => {
                    if (this._switchLock) return;
                    const masterProfile = profiles.find(p => p.isMaster && !p.isHomestead);
                    // hasPin, not requiresPin: on the home network the bypass makes requiresPin
                    // false, but /create checks the household PIN whenever there is one
                    //.
                    const masterRequiresPin = masterProfile && (masterProfile.hasPin || masterProfile.requiresPin);

                    // From Who's Watching the main account's PIN has not been asked yet, and
                    // Manage Profiles would ask it: so does this.
                    if (!this.isManageMode) {
                        if (masterRequiresPin) this.promptMasterPinEntry('create', () => this.showAddProfileModal());
                        else this.showAddProfileModal();
                        return;
                    }

                    // 1.1.19: the household PIN is always asked when there is one.
                    if (masterRequiresPin) this.promptMasterPinEntry('create', () => this.showAddProfileModal());
                    else this.showAddProfileModal();
                });
            }

            // Homestead: a profile's way to the main account is its password.
            const mainSignInBtn = overlay.querySelector('#profiles-main-signin-btn');
            if (mainSignInBtn) {
                mainSignInBtn.addEventListener('click', () => {
                    if (this._switchLock) return;
                    this.handleMainAccountRequired();
                });
            }

            // Settings: everything that is not a profile.
            const settingsBtn = overlay.querySelector('#profiles-settings-btn');
            if (settingsBtn) {
                settingsBtn.addEventListener('click', () => {
                    if (this._switchLock) return;
                    this.showSettingsMenu();
                });
            }

            // Emergency disable entry point for clients with no keyboard shortcut.
            const panicLink = overlay.querySelector('#profiles-panic-link');
            if (panicLink) {
                panicLink.addEventListener('click', (e) => {
                    e.preventDefault();
                    this.showPanicPrompt();
                });
                panicLink.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); panicLink.click(); }
                });
                this.applyPanicLinkVisibility();
            }

            // Back out of a switcher the user opened on purpose, returning to the profile
            // they were already using. Only present when there is something to return to —
            // the startup gate is a required choice and has no Cancel.
            const resumeBtn = overlay.querySelector('#profiles-resume-btn');
            if (resumeBtn) {
                resumeBtn.addEventListener('click', () => {
                    if (this._switchLock) return;
                    this.resumePreviousProfile();
                });
            }

            // "Manage Profiles" / "Done" toggle
            const manageBtn = document.getElementById('profiles-toggle-manage-btn');
            if (manageBtn) {
                manageBtn.addEventListener('click', () => {
                    if (this._switchLock) return;
                    if (this.isManageMode) {
                        this.isManageMode = false;
                        this.masterPin = null;
                        this.renderOverlayContent(overlay, profiles);
                    } else {
                        const masterProfile = profiles.find(p => p.isMaster && !p.isHomestead);
                        // isSignedInAsMaster compares against the stored id; without it the
                        // master was told to open the master.
                        this._syncMasterFromProfiles(masterProfile);

                        // Managing profiles is the master account's to do, and the server
                        // refuses it from any other. It used to work from a profile only
                        // because the master's token was kept in the browser; now a profile
                        // opens the master first, like any other switch.
                        if (!this.canActAsMain()) {
                            this.showAlert(t('switcher.manageTitle'),
                                t('switcher.manageNeedsMaster', { name: escapeHtml(masterProfile ? masterProfile.profileName : '') }));
                            return;
                        }

                        // hasPin: Manage Profiles' saves and deletes check the household PIN
                        // whenever there is one, bypass or not.
                        if (masterProfile && (masterProfile.hasPin || masterProfile.requiresPin)) {
                            this.promptMasterPinEntry('manage', () => {
                                this.isManageMode = true;
                                this.renderOverlayContent(overlay, profiles);
                            });
                        } else {
                            this.isManageMode = true;
                            this.renderOverlayContent(overlay, profiles);
                        }
                    }
                });
            }
        },

        /// Back from "Change <name>'s settings" (1.1.2.5): once Manage Profiles is drawn, that
        /// profile's Edit Profile. 1.1.3: its own method, called by renderOverlayContent with the
        /// list it drew; in 1.1.2.5 it sat at the end of attachOverlayInteractions and named a
        /// list that wasn't there, so it threw and Edit Profile never opened (staging, 8 Dec).
        _openLandingEdit: function (list) {
            if (!this._landOnEdit) return false;
            const target = this.isManageMode
                ? (list || []).find(p => p && this.normalizeGuid(p.profileUserId) === this._landOnEdit)
                : null;
            this._landOnEdit = null;
            try { sessionStorage.removeItem(this.MANAGED_RETURN_KEY); } catch (e) { /* blocked */ }
            if (!target) return false;
            this.showEditProfileModal(target);
            return true;
        },

        /// How long the PIN box waits after the last digit before checking what was typed.
        PIN_PAUSE_MS: 1500,

        /// Checks a PIN box by itself once the typing stops, so a right PIN opens without
        /// Enter. Shared by the profile PIN and the main PIN.
        ///
        /// Both boxes used to POST verify-pin on every keystroke from the fourth digit on.
        /// The server counts every one of those as a guess — it has to, or a "silent" check
        /// would be a free way to try PINs — so an eight-digit PIN typed correctly spent four
        /// wrong prefixes first, and one typo on top of that reached the lockout: a "PIN is
        /// locked" activity line and a PinLocked email for somebody who knew their PIN, and
        /// a fifth of the account's twenty guesses a day gone. Now it is one check per pause
        /// (or at once when the box is full), never the same value twice, and none at all
        /// after a 429.
        ///
        /// opts: send(pin) → fetch promise; busy() → true while a switch is underway;
        /// onRight(pin); onLocked(serverText).
        /// Returns { input, cancel, hold, takeRefusal(pin) }. takeRefusal hands back the server's
        /// answer if this exact value was just refused, so Enter can show it rather than
        /// spend another guess on the same digits; it is used once, so retyping asks again.
        _pinAutoCheck: function (pinInput, opts) {
            const refused = new Map();
            let timer = null;
            let stopped = false;
            let pending = null;

            const check = () => {
                timer = null;
                const pin = pinInput.value;
                if (stopped || pin.length < 4 || opts.busy() || pin === pending || refused.has(pin)) return;
                pending = pin;
                opts.send(pin)
                    .then(res => {
                        if (pending === pin) pending = null;
                        if (this._isMainAccountRequired(res)) { stopped = true; this.handleMainAccountRequired(); return null; }
                        if (res.status === 401) { this.handleSessionExpired(); return null; }
                        if (res.ok) {
                            // Typed on past it while the answer was coming: the box no longer
                            // holds a right PIN, and Enter will send what it does hold.
                            if (!stopped && pinInput.value === pin) opts.onRight(pin);
                            return null;
                        }
                        return res.text().then(serverText).then(text => {
                            const body = (text || '').trim();
                            if (res.status === 429) {
                                // Locked. Every further check would be refused and counted
                                // nowhere useful; say so and stop.
                                stopped = true;
                                if (timer) { clearTimeout(timer); timer = null; }
                                opts.onLocked(body);
                                return;
                            }
                            refused.set(pin, body);
                        });
                    })
                    .catch(() => {
                        // Network trouble: nothing learned. Enter still works.
                        if (pending === pin) pending = null;
                    });
            };

            const full = pinInput.maxLength > 0 ? pinInput.maxLength : 8;
            return {
                input: () => {
                    if (timer) { clearTimeout(timer); timer = null; }
                    if (stopped) return;
                    const n = pinInput.value.length;
                    if (n < 4) return;
                    // Nothing more can be typed, so there is nothing to wait for.
                    if (n >= full) check();
                    else timer = setTimeout(check, this.PIN_PAUSE_MS);
                },
                cancel: () => {
                    if (timer) { clearTimeout(timer); timer = null; }
                    stopped = true;
                },
                takeRefusal: (pin) => {
                    if (!refused.has(pin)) return undefined;
                    const body = refused.get(pin);
                    refused.delete(pin);
                    return body;
                },
                // Enter is the person saying they are done: the pending pause has no more
                // to tell us.
                hold: () => { if (timer) { clearTimeout(timer); timer = null; } }
            };
        },

        /// The PIN screen's markup: the profile's round picture, the title, four dots over
        /// the real input (which still takes typing, a TV remote's number keys and paste),
        /// round digit keys, and the button row. Shared by the profile PIN and the main PIN.
        _pinPadHtml: function (o) {
            const p = o.profile || {};
            const cutOut = p.profileImage && p.transparentAvatar;
            const key = (d, letters) => `<button type="button" class="pin-key focusable" data-digit="${d}"><span class="pin-key-digit">${d}</span>${
                letters ? `<span class="pin-key-letters" aria-hidden="true">${letters}</span>` : ''}</button>`;
            return `
                <div class="pin-entry-container jpf-pin">
                    <div class="pin-avatar profile-avatar${cutOut ? ' is-transparent' : ''}" aria-hidden="true" style="${this.avatarFaceStyle(p.avatarColor, cutOut)}">
                        ${avatarInner(p.profileImage, p.avatarInitial, /* useThumb */ true)}
                    </div>
                    <h1 class="profiles-title pin-title">${o.title}</h1>
                    <div class="pin-field">
                        <input type="text" id="${o.inputId}" class="pin-input" maxlength="8" pattern="[0-9]*" inputmode="numeric" placeholder="••••" aria-label="${o.title}" autocomplete="one-time-code" data-1p-ignore data-lpignore="true" data-bwignore data-protonpass-ignore="true" autofocus />
                        <div class="pin-dots" aria-hidden="true"><span class="pin-dot"></span><span class="pin-dot"></span><span class="pin-dot"></span><span class="pin-dot"></span></div>
                    </div>
                    <div id="${o.errorId}" class="pin-error" role="alert" style="display:none;"></div>
                    <div class="pin-keypad">
                        ${key(1, '')}${key(2, 'ABC')}${key(3, 'DEF')}
                        ${key(4, 'GHI')}${key(5, 'JKL')}${key(6, 'MNO')}
                        ${key(7, 'PQRS')}${key(8, 'TUV')}${key(9, 'WXYZ')}
                        <span class="pin-key-spacer"></span>${key(0, '')}<button type="button" class="pin-key pin-key-back focusable" data-digit="back" aria-label="${t('common.remove')}">
                            <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M21 5H9l-6 7 6 7h12a1 1 0 0 0 1-1V6a1 1 0 0 0-1-1z"></path><path d="M17 9l-6 6M11 9l6 6"></path></svg>
                        </button>
                    </div>
                    <div class="pin-actions jpf-actions">
                        <button id="${o.cancelId}" class="profiles-btn btn-secondary">${o.cancelLabel}</button>
                        <button id="${o.submitId}" class="profiles-btn btn-primary">${o.submitLabel}</button>
                    </div>
                    ${o.forgot ? `<button type="button" class="jpf-pin-forgot focusable">${t('pinReset.forgot')}</button>` : ''}
                </div>
            `;
        },

        /// "Forgot the household PIN?" on a household PIN prompt (1.1.2): the main
        /// account's password, typed now, and a new PIN twice. The server checks the password
        /// with Jellyfin and counts every try (household-pin/reset).
        _bindPinForgot: function (container) {
            const link = container && container.querySelector('.jpf-pin-forgot');
            if (!link) return;
            link.addEventListener('click', (e) => { e.preventDefault(); this.showHouseholdPinReset(); });
        },

        showHouseholdPinReset: function () {
            if (document.getElementById('profiles-pin-reset-dialog')) return Promise.resolve();
            const apiClient = ApiClient;
            const st = this.readMasterState();
            const token = (st && st.token) || apiClient.accessToken();
            return fetch(apiClient.getUrl('plugins/homestead/household-pin/reset'), { headers: this.jsonHeaders(token) })
                .then(res => res.ok ? res.json() : null)
                .catch(() => null)
                .then(state => {
                    const available = state && (state.Available !== undefined ? state.Available : state.available);
                    if (!available) {
                        this.showAlert(t('pinReset.title'), t('pinReset.askAdmin'));
                        return;
                    }
                    const mainName = (state.MainAccountName || state.mainAccountName || '');
                    this.applyLook();
                    const dialog = document.createElement('div');
                    dialog.id = 'profiles-pin-reset-dialog';
                    dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
                    dialog.style.zIndex = String(DIALOG_Z);
                    dialog.innerHTML = `
                        <form class="jpf-dialog" role="dialog" aria-modal="true" aria-labelledby="jpf-pin-reset-title" autocomplete="off">
                            <h2 class="jpf-dialog-title" id="jpf-pin-reset-title">${t('pinReset.title')}</h2>
                            <label class="jpf-dialog-label" for="jpf-pin-reset-password">${mainName ? t('pinReset.passwordOf', { name: escapeHtml(mainName) }) : t('pinReset.password')}</label>
                            <input type="password" id="jpf-pin-reset-password" class="jpf-dialog-input" autocomplete="current-password" aria-describedby="jpf-pin-reset-password-hint" />
                            <div class="form-hint" id="jpf-pin-reset-password-hint" style="margin: 6px 0 14px;">${t('pinReset.passwordHint', { name: escapeHtml(mainName || t('pinReset.mainAccount')) })}</div>
                            <label class="jpf-dialog-label" for="jpf-pin-reset-new">${t('pinReset.newPin')}</label>
                            <input type="password" id="jpf-pin-reset-new" class="jpf-dialog-input" inputmode="numeric" maxlength="4" pattern="[0-9]*" autocomplete="off" data-1p-ignore data-lpignore="true" />
                            <label class="jpf-dialog-label" for="jpf-pin-reset-again">${t('pinReset.repeatPin')}</label>
                            <input type="password" id="jpf-pin-reset-again" class="jpf-dialog-input" inputmode="numeric" maxlength="4" pattern="[0-9]*" autocomplete="off" data-1p-ignore data-lpignore="true" />
                            <div id="jpf-pin-reset-error" class="form-error" role="alert" style="display:none;"></div>
                            <div class="jpf-actions">
                                <button type="button" id="jpf-pin-reset-cancel" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                                <button type="submit" id="jpf-pin-reset-submit" class="profiles-btn btn-primary">${t('pinReset.reset')}</button>
                            </div>
                        </form>`;
                    document.body.appendChild(dialog);
                    const form = dialog.querySelector('form');
                    const err = dialog.querySelector('#jpf-pin-reset-error');
                    const show = (text) => { err.textContent = text; err.style.display = 'block'; };
                    const close = () => dialog.remove();
                    dialog.querySelector('#jpf-pin-reset-cancel').addEventListener('click', close);
                    dialog.addEventListener('keydown', (e) => { if (e.key === 'Escape') { e.preventDefault(); close(); } });
                    form.addEventListener('submit', (e) => {
                        e.preventDefault();
                        const password = dialog.querySelector('#jpf-pin-reset-password').value;
                        const pin = dialog.querySelector('#jpf-pin-reset-new').value.trim();
                        const again = dialog.querySelector('#jpf-pin-reset-again').value.trim();
                        if (!/^[0-9]{4}$/.test(pin)) { show(t('pinReset.pinFormat')); return; }
                        if (pin !== again) { show(t('pinReset.pinsDiffer')); return; }
                        const submit = dialog.querySelector('#jpf-pin-reset-submit');
                        submit.disabled = true;
                        fetch(apiClient.getUrl('plugins/homestead/household-pin/reset'), {
                            method: 'POST',
                            headers: this.jsonHeaders(token),
                            body: JSON.stringify({ Password: password, NewPin: pin })
                        })
                            .then(res => {
                                if (res.ok) return null;
                                return res.text().then(serverText).then(text => {
                                    let msg = text;
                                    try { const parsed = JSON.parse(text); msg = typeof parsed === 'string' ? parsed : (parsed && (parsed.message || parsed.Message)) || text; } catch (x) { /* plain text */ }
                                    throw new Error(msg || String(res.status));
                                });
                            })
                            .then(() => {
                                close();
                                this.masterPin = null;
                                this.showAlert(t('pinReset.title'), t('pinReset.done'));
                            })
                            .catch(error => { submit.disabled = false; show((error && error.message) || ''); });
                    });
                    const first = dialog.querySelector('#jpf-pin-reset-password');
                    if (first) first.focus();
                });
        },

        /// Wires the dots and the digit keys to the input. A key press edits the input and
        /// fires its 'input' event, so the screen's own checking (_pinAutoCheck) sees exactly
        /// what it sees for typing. With a touch screen the on-screen keys replace the
        /// phone's keyboard (inputmode none); a keyboard, a remote's number keys and paste
        /// still type into the input.
        _bindPinPad: function (content, input) {
            const field = content.querySelector('.pin-field');
            const dotsBox = content.querySelector('.pin-dots');
            const typed = () => String(input.value || '');
            const drawDots = () => {
                if (!dotsBox || !dotsBox.children) return;
                const len = typed().length;
                const n = Math.min(8, Math.max(4, len));
                if (dotsBox.children.length !== n) {
                    dotsBox.innerHTML = new Array(n + 1).join('<span class="pin-dot"></span>');
                }
                Array.prototype.forEach.call(dotsBox.children, (dot, i) => dot.classList.toggle('is-filled', i < len));
            };
            input.addEventListener('input', drawDots);

            // A touch screen: the keys replace the phone's keyboard, and there is no keyboard
            // focus to show on the dots.
            let touch = false;
            try {
                const isTv = document.documentElement.classList.contains('jpf-tv');
                touch = !isTv && !!window.matchMedia && window.matchMedia('(pointer: coarse)').matches;
                if (touch) input.setAttribute('inputmode', 'none');
            } catch (e) { /* keep the numeric keyboard */ }
            input.addEventListener('focus', () => { if (field && !touch) field.classList.add('is-focused'); });
            input.addEventListener('blur', () => field && field.classList.remove('is-focused'));

            // Held while a PIN is being checked: nothing more is taken until the answer.
            let locked = false;
            const lock = (on) => {
                locked = !!on;
                input.readOnly = locked;
                if (field) field.classList.toggle('is-checking', locked);
            };
            const edit = (digit) => {
                if (locked) return;
                const max = parseInt(input.getAttribute('maxlength'), 10) || 8;
                if (digit === 'back') input.value = typed().slice(0, -1);
                else if (typed().length < max) input.value = typed() + digit;
                else return;
                input.dispatchEvent(new Event('input', { bubbles: true }));
            };
            content.querySelectorAll('.pin-key').forEach(btn => {
                btn.addEventListener('click', (e) => {
                    e.preventDefault();
                    edit(btn.getAttribute('data-digit'));
                });
            });
            // Digits typed while a key has focus (a remote moved onto the pad) still count.
            const pad = content.querySelector('.pin-keypad');
            if (pad) {
                pad.addEventListener('keydown', (e) => {
                    if (locked && (/^[0-9]$/.test(e.key) || e.key === 'Backspace')) { e.preventDefault(); return; }
                    if (/^[0-9]$/.test(e.key)) { e.preventDefault(); edit(e.key); }
                    else if (e.key === 'Backspace') { e.preventDefault(); edit('back'); }
                });
            }
            drawDots();
            return {
                // An error is an answer: the pad takes digits again.
                error: (on) => { if (field) field.classList.toggle('is-error', !!on); if (on) lock(false); drawDots(); },
                lock: lock,
                locked: () => locked
            };
        },

        promptPinEntry: function (profileId) {
            this.beginNavigation();
            const content = document.querySelector('.profiles-modal-content');
            const pinProfile = (this.currentProfiles || []).find(p => this.normalizeGuid(p.profileUserId) === this.normalizeGuid(profileId));
            content.innerHTML = this._pinPadHtml({
                profile: pinProfile, title: t('pin.enterProfilePin'),
                inputId: 'profile-pin-input', errorId: 'pin-error-msg',
                cancelId: 'pin-cancel-btn', cancelLabel: t('common.back'),
                submitId: 'pin-submit-btn', submitLabel: t('common.unlock'),
                // the main account's PIN is the household PIN.
                forgot: !!(pinProfile && pinProfile.isMaster)
            });
            this._bindPinForgot(content);

            const pinInput = document.getElementById('profile-pin-input');
            const errorMsg = document.getElementById('pin-error-msg');
            const pad = this._bindPinPad(content, pinInput);
            pinInput.focus();

            // Prevents a second switch from firing if one is already in progress.
            let switchInProgress = false;

            const showPinError = (msg) => {
                switchInProgress = false;
                errorMsg.textContent = msg || t('pin.incorrectPin');
                errorMsg.style.display = 'block';
                pinInput.value = '';
                pad.error(true);
                // setTimeout avoids re-triggering the 'input' clearError listener on refocus
                setTimeout(() => pinInput.focus(), 0);
            };

            const clearError = () => {
                errorMsg.style.display = 'none';
                errorMsg.textContent = '';
                pad.error(false);
            };

            // Checked once the typing pauses — see _pinAutoCheck for why not per keystroke.
            // A wrong answer shows nothing yet: the person may still be typing.
            const auto = this._pinAutoCheck(pinInput, {
                send: (pin) => {
                    const masterState = this.readMasterState();
                    if (!masterState) return Promise.reject(new Error('no master'));
                    return fetch(ApiClient.getUrl('plugins/homestead/verify-pin'), {
                        method: 'POST',
                        headers: this.jsonHeaders(masterState.token),
                        body: JSON.stringify({ profileId: profileId, pin: pin })
                    });
                },
                busy: () => switchInProgress || this._switchLock,
                onRight: (pin) => {
                    if (switchInProgress || this._switchLock) return;
                    switchInProgress = true;
                    this.executeProfileSwitch(profileId, pin, () => {
                        // Verify said OK but switch failed (edge case) — reset silently
                        switchInProgress = false;
                    });
                },
                onLocked: (msg) => showPinError(msg || t('pin.incorrectPin'))
            });

            // The 4th digit unlocks, as in the Starkfin apps: every PIN set since Homestead
            // 1.0.0 is four digits. It sends what Unlock sends. A longer, older PIN can't be
            // typed past four this way; pasted or filled in one go it skips this, and the pause
            // check and Unlock still take it.
            let typedLength = 0;
            pinInput.addEventListener('input', () => {
                clearError();
                const grew = pinInput.value.length > typedLength;
                typedLength = pinInput.value.length;
                if (grew && /^[0-9]{4}$/.test(pinInput.value)) { submitPin(); return; }
                auto.input();
            });

            // Manual submit — only place where we show an error on wrong PIN
            const submitPin = () => {
                if (switchInProgress || this._switchLock) return;
                auto.hold();
                const pin = pinInput.value;
                if (!pin) return;
                // Just checked and refused: the same digits again would only spend another
                // of the account's guesses to hear the same answer.
                const refusal = auto.takeRefusal(pin);
                if (refusal !== undefined) { showPinError(refusal || t('pin.incorrectPin')); return; }
                switchInProgress = true;
                pad.lock(true);
                this.executeProfileSwitch(profileId, pin, (msg) => {
                    switchInProgress = false;
                    showPinError(msg);
                });
            };

            document.getElementById('pin-submit-btn').addEventListener('click', submitPin);
            pinInput.addEventListener('keydown', (e) => {
                if (e.key === 'Enter') submitPin();
            });

            document.getElementById('pin-cancel-btn').addEventListener('click', () => {
                auto.cancel();
                this.isManageMode = false;
                this.showProfileOverlay(this.currentProfiles);
            });
        },

        promptMasterPinEntry: function (actionType, callback) {
            this.beginNavigation();
            const masterProfile = this.currentProfiles.find(p => p.isMaster && !p.isHomestead);
            if (!masterProfile) return;

            const content = document.querySelector('.profiles-modal-content');
            content.innerHTML = this._pinPadHtml({
                profile: masterProfile, title: t('pin.enterMasterPin'),
                inputId: 'master-pin-input', errorId: 'master-pin-error-msg',
                cancelId: 'master-pin-cancel-btn', cancelLabel: t('common.cancel'),
                submitId: 'master-pin-submit-btn', submitLabel: t('common.submit'),
                forgot: true
            });
            this._bindPinForgot(content);

            const pinInput = document.getElementById('master-pin-input');
            const errorMsg = document.getElementById('master-pin-error-msg');
            const pad = this._bindPinPad(content, pinInput);
            pinInput.focus();

            let verified = false; // prevent callback firing more than once

            const showPinError = (msg) => {
                verified = false;
                errorMsg.textContent = msg || t('pin.incorrectPin');
                errorMsg.style.display = 'block';
                pinInput.value = '';
                pad.error(true);
                setTimeout(() => pinInput.focus(), 0);
            };

            const clearError = () => {
                errorMsg.style.display = 'none';
                errorMsg.textContent = '';
                pad.error(false);
            };

            // Manual submit — only place where we show an error on wrong master PIN
            let verifyInProgress = false;

            // Checked once the typing pauses, not per keystroke — see _pinAutoCheck. Every
            // prefix of the main PIN was a counted guess at the account's own PIN.
            const auto = this._pinAutoCheck(pinInput, {
                send: (pin) => {
                    const masterState = this.readMasterState();
                    if (!masterState) return Promise.reject(new Error('no master'));
                    return fetch(ApiClient.getUrl('plugins/homestead/verify-pin'), {
                        method: 'POST',
                        headers: this.jsonHeaders(masterState.token),
                        body: JSON.stringify({ profileId: masterProfile.profileUserId, pin: pin, household: true })
                    });
                },
                busy: () => verified || verifyInProgress,
                onRight: (pin) => {
                    if (verified || verifyInProgress) return;
                    verified = true;
                    this.masterPin = pin;
                    callback();
                },
                onLocked: (msg) => showPinError(msg || t('pin.incorrectMasterPin'))
            });

            // The 4th digit unlocks, as in the Starkfin apps: every PIN set since Homestead
            // 1.0.0 is four digits. It sends what Unlock sends. A longer, older PIN can't be
            // typed past four this way; pasted or filled in one go it skips this, and the pause
            // check and Unlock still take it.
            let typedLength = 0;
            pinInput.addEventListener('input', () => {
                clearError();
                const grew = pinInput.value.length > typedLength;
                typedLength = pinInput.value.length;
                if (grew && /^[0-9]{4}$/.test(pinInput.value)) { submitPin(); return; }
                auto.input();
            });

            const submitPin = () => {
                if (verifyInProgress || verified) return;
                auto.hold();
                const pin = pinInput.value;
                if (!pin) return;
                // Just checked and refused: asking again spends another guess for the
                // same answer.
                const refusal = auto.takeRefusal(pin);
                if (refusal !== undefined) { showPinError(refusal || t('pin.incorrectMasterPin')); return; }
                const masterState = this.readMasterState();
                if (!masterState) return;

                verifyInProgress = true;
                pad.lock(true);
                fetch(ApiClient.getUrl('plugins/homestead/verify-pin'), {
                    method: 'POST',
                    headers: this.jsonHeaders(masterState.token),
                    body: JSON.stringify({ profileId: masterProfile.profileUserId, pin: pin, household: true })
                })
                .then(res => {
                    verifyInProgress = false;
                    if (this._isMainAccountRequired(res)) {
                        this.handleMainAccountRequired();
                        throw new Error('Session expired');
                    }
                    if (res.status === 401) {
                        this.handleSessionExpired();
                        throw new Error('Session expired');
                    }
                    if (!res.ok) {
                        return res.text().then(serverText).then(text => {
                            throw new Error(text || t('pin.incorrectMasterPin'));
                        });
                    }
                    this.masterPin = pin;
                    verified = true;
                    callback();
                })
                .catch(err => {
                    verifyInProgress = false;
                    if (err.message !== 'Session expired') {
                        showPinError(this._pinWording(err.message) || t('pin.incorrectMasterPin'));
                    }
                });
            };

            document.getElementById('master-pin-submit-btn').addEventListener('click', submitPin);
            pinInput.addEventListener('keydown', (e) => {
                if (e.key === 'Enter') submitPin();
            });

            document.getElementById('master-pin-cancel-btn').addEventListener('click', () => {
                auto.cancel();
                this.showProfileOverlay(this.currentProfiles);
            });
        },

        // onError: optional callback(message) invoked on a failed switch.
        // Callers capture their own DOM references via closure so we never re-query
        // the DOM inside an async callback (which can race against overlay teardown).
        /// Puts the picker into "working on it" while a switch is in flight.
        ///
        /// The switch is a round trip to the server and then a full page reload. On a phone
        /// that is a couple of seconds during which nothing on screen changed at all, so the
        /// only reasonable reading was that the tap had missed — and the reporter kept
        /// tapping. _switchLock already made the extra taps harmless; it just never said so.
        setSwitchBusy: function (profileId, busy) {
            const overlay = document.getElementById('profiles-gate-overlay');
            if (overlay) {
                overlay.classList.toggle('is-switching', busy);
                if (busy) overlay.setAttribute('aria-busy', 'true');
                else overlay.removeAttribute('aria-busy');

                // Matched by normalised id rather than an attribute selector, so a profile
                // id can never be read as one.
                const wanted = busy ? this.normalizeGuid(profileId) : null;
                overlay.querySelectorAll('.profile-card').forEach(card => {
                    const isTarget = !!wanted
                        && this.normalizeGuid(card.getAttribute('data-id')) === wanted;
                    card.classList.toggle('is-switching', isTarget);
                });
            }

            // Started from a PIN prompt, the button is what the user is looking at — the
            // card behind it may not even be on screen.
            ['pin-submit-btn', 'master-pin-submit-btn'].forEach(id => {
                const btn = document.getElementById(id);
                if (btn) btn.classList.toggle('is-busy', busy);
            });
        },

        executeProfileSwitch: function (profileId, pin, onError) {
            if (this._switchLock) return;

            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState) return;

            this._switchLock = true;
            this.setSwitchBusy(profileId, true);
            const url = apiClient.getUrl('plugins/homestead/switch');

            fetch(url, {
                method: 'POST',
                headers: this.jsonHeaders(masterState.token),
                body: JSON.stringify({ profileId: profileId, pin: pin })
            })
            .then(res => {
                if (this._isMainAccountRequired(res)) {
                    this._switchLock = false;
                    this.handleMainAccountRequired();
                    throw new Error('Session expired');
                }
                if (!res.ok) {
                    return res.text().then(serverText).then(text => {
                        const body = (text || '').trim();
                        // Our own 401 (caller's token rejected) has an empty body. A 401 with a
                        // message came from something failing further in — the target profile,
                        // not the caller — so signing the master out would be wrong (issue #15).
                        if (res.status === 401 && !body) {
                            this._switchLock = false;
                            this.handleSessionExpired();
                            throw new Error('Session expired');
                        }
                        throw new Error(body || t('pin.incorrectPin'));
                    });
                }
                return res.json();
            })
            .then(data => {
                const activeProfileToken = data.activeProfileToken || data.ActiveProfileToken;
                const jellyfinUserId = data.jellyfinUserId || data.JellyfinUserId;

                // The session being left (the one in use), ended once the new one is safely
                // stored below, unless it is the main account's kept session. Switching to
                // the main account mints a new main session, which is kept in place of the
                // old one.
                const leavingToken = apiClient.accessToken();
                const leavingUser = this.normalizeGuid(apiClient.getCurrentUserId() || '');
                const kept = this._readMainToken();
                const toMain = this.normalizeGuid(jellyfinUserId) === this.normalizeGuid(masterState.masterUserId);

                // Before anything else is written, because this is the one write that has
                // to survive the reload. Without it the token lives only on this page's
                // ApiClient, and the reload signs back in as whoever was there before —
                // right name in the header, wrong account underneath. Bail here rather
                // than leave session keys describing a switch that will not happen.
                if (!this.updateStoredCredentials(activeProfileToken, jellyfinUserId)) {
                    this._switchLock = false;
                    this.setSwitchBusy(profileId, false);
                    this.showAlert(t('switcher.notSavedTitle'), t('switcher.notSavedBody'));
                    return;
                }

                this._sessionSet(this.config.activeSessionKey, activeProfileToken);

                // The profile session being left is ended. The main account's kept session
                // is not (1.1.0, as in the apps): it is what the next switch uses. Coming
                // back to the main account is a /switch with the household PIN, and its
                // new session takes the old one's place.
                //
                // 1.1.3: the account switched to had its earlier sessions on this
                // device ended by the server already (SameDeviceSessions, then Jellyfin itself
                // for this device id), so they aren't ended again here. Picking the main
                // account's own tile ended its old session twice, the second time with a 401.
                const target = this.normalizeGuid(jellyfinUserId);
                if (toMain) {
                    if (kept && kept.token !== activeProfileToken && kept.token !== leavingToken
                        && this.normalizeGuid(kept.userId || '') !== target) this._endSession(kept.token);
                    this._storeMainToken(activeProfileToken, jellyfinUserId);
                }
                if (leavingToken && leavingToken !== activeProfileToken && leavingUser !== target
                    && !(kept && kept.token === leavingToken && !toMain)) this._endSession(leavingToken);

                // A switch has happened; there is no longer an earlier profile to go back to.
                this._resumeState = null;

                const profile = this.currentProfiles.find(p => this.normalizeGuid(p.profileUserId) === this.normalizeGuid(profileId));
                if (profile) {
                    this._sessionSet('jellyfin_profiles_active_info', JSON.stringify({
                        name: profile.profileName,
                        color: profile.avatarColor,
                        initial: profile.avatarInitial,
                        profileImage: profile.profileImage || null,
                        transparent: !!profile.transparentAvatar
                    }));
                }

                apiClient.setAuthenticationInfo(activeProfileToken, jellyfinUserId);

                // The overlay is opaque and covers the viewport, so leaving it up is all it
                // takes to keep the old page out of sight — and it keeps the spinner on
                // screen for however long the reload costs. Blanking the document instead
                // meant a phone showed several seconds of black with nothing to say the tap
                // had registered. Only the background is calmed towards the next page.
                const leavingBg = this._captureLeavingBackground();
                // A second layer under the gate, in its colour, for as long as this page
                // lives. The gate is the cover while it stays up; this is for the moment
                // it does not — whatever takes it down before the navigation lands, the
                // old profile's home is not what shows. Only the reload failing takes it
                // down (_reloadFailed), so there is no backstop timer to race the reload.
                this._holdCoverForSwitch();
                const overlay = document.getElementById('profiles-gate-overlay');
                if (overlay) {
                    overlay.style.transition = 'background 0.2s ease';
                    overlay.style.background = leavingBg;
                } else {
                    // Menu-mode switch with no gate on screen: nothing is covering the app,
                    // so the old page does still have to be hidden before it repaints.
                    document.documentElement.style.cssText =
                        'opacity:0;background:' + leavingBg + ';color-scheme:'
                        + (this._isLightColour(leavingBg) ? 'light' : 'dark');
                }
                this._reloading = true;
                localStorage.setItem(this.config.switchingKey, '1');
                this.reloadAtHome();
            })
            .catch(err => {
                this._switchLock = false;
                this.setSwitchBusy(profileId, false);
                if (err.message === 'Session expired') return;
                if (typeof onError === 'function') {
                    // Caller has closed-over references to the DOM — no re-query needed
                    onError(this._pinWording(err.message) || t('pin.incorrectPin'));
                } else {
                    // Fallback: no PIN screen is currently shown (e.g. direct card tap without PIN prompt)
                    this.isManageMode = false;
                    this.interceptHomeAndShowProfiles();
                }
            });
        },

        // ── Avatar images ──────────────────────────────────────────────────────────
        // Two renderings are produced for every picture: a master used where the avatar is
        // shown large, and a thumbnail used by grids and switcher cards. Twenty full-size
        // avatars in a picker would otherwise decode about twenty megabytes of bitmap,
        // which is enough to stall the TV browsers this plugin supports.
        //
        // Both are produced here, in the browser, so the plugin needs no server-side image
        // library. It also means the accepted input set is "whatever this browser can
        // decode" while the stored output stays deliberately narrow.

        IMAGE_MASTER_SIZE: 512,
        IMAGE_THUMB_SIZE: 128,
        IMAGE_JPEG_QUALITY: 0.85,

        /// The sizes to render a picture at, from the server's picture quality setting.
        /// Anything missing or out of range falls back to the standard sizes above, which
        /// are what every picture was before the setting existed — and what a server older
        /// than it expects, since it will refuse anything over 2 MB.
        parseImageSpec: function (raw) {
            const pick = (k) => raw ? (raw[k] !== undefined ? raw[k] : raw[k.charAt(0).toUpperCase() + k.slice(1)]) : undefined;
            const size = Number(pick('masterSize'));
            const thumb = Number(pick('thumbSize'));
            const quality = Number(pick('jpegQuality'));
            return {
                masterSize: size >= 128 && size <= 4096 ? size : this.IMAGE_MASTER_SIZE,
                thumbSize: thumb >= 64 && thumb <= 1024 ? thumb : this.IMAGE_THUMB_SIZE,
                jpegQuality: quality > 0 && quality <= 1 ? quality : this.IMAGE_JPEG_QUALITY
            };
        },

        imageSpec: function () {
            return this._imageSpec || this.parseImageSpec(null);
        },

        /// Formats refused before we even try to decode, each with a reason worth showing.
        /// Everything else is handed to the browser: if it decodes, we can store it.
        _rejectImageFile: function (file) {
            const name = (file.name || '').toLowerCase();
            const type = (file.type || '').toLowerCase();

            // The common case by a distance: iPhones shoot HEIC by default, and only Safari
            // can decode it. Elsewhere the canvas load simply fails, so without this the
            // user gets silence and no idea why.
            if (type.includes('heic') || type.includes('heif') || /\.hei[cf]$/.test(name)) {
                return t('errors.heicUnsupported');
            }

            // SVG can carry script, and these files are served back from the server's own
            // origin. Not worth it for an avatar.
            if (type.includes('svg') || /\.svgz?$/.test(name)) {
                return t('errors.svgUnsupported');
            }

            if (file.size > 25 * 1024 * 1024) {
                return t('errors.imageTooLarge');
            }

            return null;
        },

        /// Reads a File into a decoded <img>. Rejects with a message fit to show the user.
        loadImageFromFile: function (file) {
            return new Promise((resolve, reject) => {
                const reason = this._rejectImageFile(file);
                if (reason) { reject(new Error(reason)); return; }

                const reader = new FileReader();
                reader.onerror = () => reject(new Error(t('errors.fileUnreadable')));
                reader.onload = (event) => {
                    const img = new Image();
                    img.onload = () => {
                        if (!img.width || !img.height) {
                            reject(new Error(t('errors.imageEmpty')));
                            return;
                        }
                        resolve(img);
                    };
                    // Reached for any format this browser cannot decode — including a HEIC
                    // that slipped past the check above with an empty MIME type.
                    img.onerror = () => reject(new Error(t('errors.imageFormatUnsupported')));
                    img.src = event.target.result;
                };
                reader.readAsDataURL(file);
            });
        },

        /// Loads a URL into an <img> for cropping. Used when someone picks an avatar from the
        /// administrator's library. The canvas has to stay untainted or the crop cannot be
        /// re-encoded, so anything off-origin is requested with CORS — that is the packaged
        /// clients, where the page origin is the app rather than the server.
        loadImageFromUrl: function (url) {
            const resolved = pluginUrl(url);
            return new Promise((resolve, reject) => {
                const img = new Image();
                img.onload = () => resolve(img);
                img.onerror = () => reject(new Error(t('errors.imageLoadFailed')));
                try {
                    if (new URL(resolved, window.location.href).origin !== window.location.origin) {
                        img.crossOrigin = 'anonymous';
                    }
                } catch (e) { /* unparseable — treat as same-origin */ }
                img.src = resolved;
            });
        },

        /// Smallest zoom at which the image still covers a square of `size`.
        _coverZoom: function (img, size) {
            return Math.max(size / img.width, size / img.height);
        },

        /// Keeps the image covering the viewport, so a crop can never include blank edges.
        _clampCrop: function (img, viewport, crop) {
            const w = img.width * crop.zoom;
            const h = img.height * crop.zoom;
            return {
                zoom: crop.zoom,
                x: Math.min(0, Math.max(viewport - w, crop.x)),
                y: Math.min(0, Math.max(viewport - h, crop.y))
            };
        },

        /// Renders the cropped square at `outSize` onto a canvas.
        _cropCanvas: function (img, viewport, crop, outSize) {
            const canvas = document.createElement('canvas');
            canvas.width = outSize;
            canvas.height = outSize;
            const ctx = canvas.getContext('2d');
            const k = outSize / viewport;
            ctx.drawImage(img, crop.x * k, crop.y * k, img.width * crop.zoom * k, img.height * crop.zoom * k);
            return canvas;
        },

        /// Renders the cropped square at `outSize` and returns it as a data URL.
        /// PNG is used when the source has transparency — re-encoding a cut-out avatar as
        /// JPEG would fill the transparent area with black.
        renderCrop: function (img, viewport, crop, outSize, preferPng) {
            const canvas = this._cropCanvas(img, viewport, crop, outSize);
            return preferPng ? canvas.toDataURL('image/png') : canvas.toDataURL('image/jpeg', this.imageSpec().jpegQuality);
        },

        /// Reads an image's alpha channel at low resolution and answers the two separate
        /// questions the picker has about it. One decode, two answers.
        ///
        ///   hasAlpha — is any pixel less than fully opaque? Decides PNG over JPEG, where
        ///              a single soft pixel is enough to matter, because re-encoding a
        ///              cut-out as JPEG fills the transparent area with black.
        ///
        ///   cutout   — is this shaped art rather than a rectangular photo? Decides
        ///              whether to paint the avatar colour behind it (issue #23). This is
        ///              a much stricter question and deliberately not the same test: an
        ///              antialiased edge or a soft border makes hasAlpha true, and must
        ///              not be allowed to switch somebody's background off.
        ///
        /// cutout reads the corners, because `object-fit: cover` means the corners are the
        /// only place the colour is ever visible. A circular avatar has four transparent
        /// corners; a photograph has none.
        _alphaProfile: function (source) {
            const out = { hasAlpha: false, cutout: false };
            try {
                const s = 32;
                const canvas = document.createElement('canvas');
                canvas.width = s; canvas.height = s;
                const ctx = canvas.getContext('2d');
                ctx.drawImage(source, 0, 0, s, s);
                const data = ctx.getImageData(0, 0, s, s).data;

                for (let i = 3; i < data.length; i += 4) {
                    if (data[i] < 250) { out.hasAlpha = true; break; }
                }

                // Nothing is transparent at all, so there is no shape to work around and
                // the corner walk cannot say otherwise.
                if (!out.hasAlpha) return out;

                // A corner counts as cut away only when a whole 4x4 block of it is clear.
                // One outermost pixel would let a single stray sample decide this.
                const BLOCK = 4;
                const corners = [[0, 0], [s - BLOCK, 0], [0, s - BLOCK], [s - BLOCK, s - BLOCK]];
                let clearCorners = 0;

                for (let c = 0; c < corners.length; c++) {
                    const cx = corners[c][0];
                    const cy = corners[c][1];
                    let clear = true;
                    for (let y = cy; y < cy + BLOCK && clear; y++) {
                        for (let x = cx; x < cx + BLOCK && clear; x++) {
                            if (data[(y * s + x) * 4 + 3] >= 16) clear = false;
                        }
                    }
                    if (clear) clearCorners++;
                }

                // Three of four rather than all four: a circle with one stray opaque
                // sample still counts, a rectangle with one rounded corner still does not.
                out.cutout = clearCorners >= 3;
            } catch (e) { /* tainted canvas or no context — assume an opaque photo */ }
            return out;
        },

        /// True when any pixel is not fully opaque. Sampled at low resolution — this only
        /// decides an output format, so an exact answer is not worth the work.
        _hasTransparency: function (img) {
            return this._alphaProfile(img).hasAlpha;
        },

        /// Opens the crop editor. Calls back with { image, thumb } data URLs, or does
        /// nothing if the user cancels.
        ///
        /// Supports all three input modes the supported clients need: mouse drag, touch
        /// drag, and D-pad (arrows pan, +/- zoom, and the zoom slider is focusable).
        showCropDialog: function (img, onDone) {
            const VIEW = 260;
            const preferPng = this._hasTransparency(img);

            const minZoom = this._coverZoom(img, VIEW);
            let crop = this._clampCrop(img, VIEW, {
                zoom: minZoom,
                // Start centred — the subject of a photo is far more often in the middle
                // than in a corner.
                x: (VIEW - img.width * minZoom) / 2,
                y: (VIEW - img.height * minZoom) / 2
            });

            const dialog = document.createElement('div');
            dialog.id = 'profiles-crop-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            this.applyLook();
            dialog.innerHTML = `
                <div class="jpf-dialog jpf-dialog-crop" role="dialog" aria-modal="true" aria-labelledby="profiles-crop-title">
                    <h2 class="jpf-dialog-title" id="profiles-crop-title">${t('avatar.positionYourPicture')}</h2>
                    <p class="jpf-dialog-text">
                        ${t('avatar.dragOrArrows')}
                    </p>
                    <!-- data-profiles-own-keys marks the arrows as this element's own, so
                         the focus trap leaves them for panning. It is on the view and not
                         the dialog so the buttons below stay reachable by remote. -->
                    <div id="profiles-crop-view" tabindex="0" data-profiles-own-keys="1" style="
                        width:${VIEW}px; height:${VIEW}px; margin:0 auto; border-radius:50%;
                        overflow:hidden; position:relative; cursor:grab; touch-action:none;
                        background:var(--jpf-bg); outline-offset:3px;">
                        <canvas id="profiles-crop-canvas" width="${VIEW}" height="${VIEW}"
                                style="display:block; width:${VIEW}px; height:${VIEW}px;"></canvas>
                    </div>
                    <input type="range" id="profiles-crop-zoom" min="1" max="4" step="0.01" value="1"
                           style="width:100%; margin:16px 0 4px 0;" aria-label="${t('avatar.zoom')}" />
                    <div class="jpf-actions">
                        <button id="profiles-crop-cancel" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                        <button id="profiles-crop-save" class="profiles-btn btn-primary">${t('avatar.usePicture')}</button>
                    </div>
                </div>
            `;
            document.body.appendChild(dialog);

            const view = dialog.querySelector('#profiles-crop-view');
            const canvas = dialog.querySelector('#profiles-crop-canvas');
            const ctx = canvas.getContext('2d');
            const zoomInput = dialog.querySelector('#profiles-crop-zoom');

            const draw = () => {
                ctx.clearRect(0, 0, VIEW, VIEW);
                ctx.drawImage(img, crop.x, crop.y, img.width * crop.zoom, img.height * crop.zoom);
            };
            draw();

            const setZoom = (multiplier, anchorX, anchorY) => {
                const next = Math.max(1, Math.min(4, multiplier));
                const newZoom = minZoom * next;
                // Zoom about a point so the image does not lurch sideways: keep whatever
                // was under the anchor in the same place.
                const ax = anchorX === undefined ? VIEW / 2 : anchorX;
                const ay = anchorY === undefined ? VIEW / 2 : anchorY;
                const ratio = newZoom / crop.zoom;
                crop = this._clampCrop(img, VIEW, {
                    zoom: newZoom,
                    x: ax - (ax - crop.x) * ratio,
                    y: ay - (ay - crop.y) * ratio
                });
                zoomInput.value = String(next);
                draw();
            };

            zoomInput.addEventListener('input', () => setZoom(parseFloat(zoomInput.value)));

            // ── Dragging ──────────────────────────────────────────────────────────
            // Movement and release are tracked on window, not on the circle. Pointer
            // capture used to be what kept a gesture alive, and it is not dependable
            // across the clients this runs on — a throw from setPointerCapture aborted
            // the handler before dragging was ever set, which is why panning did nothing
            // while the zoom slider still worked. Capture is now best-effort only.
            let dragging = false, lastX = 0, lastY = 0, pinchStart = 0, pinchZoomStart = 1;
            const activePointers = new Map();

            const beginPointer = (id, x, y) => {
                activePointers.set(id, { x: x, y: y });
                if (activePointers.size === 1) {
                    dragging = true; lastX = x; lastY = y;
                    view.style.cursor = 'grabbing';
                } else if (activePointers.size === 2) {
                    const pts = Array.from(activePointers.values());
                    pinchStart = Math.hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y);
                    pinchZoomStart = parseFloat(zoomInput.value);
                }
            };

            const movePointer = (id, x, y) => {
                if (!activePointers.has(id)) return;
                activePointers.set(id, { x: x, y: y });

                if (activePointers.size === 2 && pinchStart > 0) {
                    const pts = Array.from(activePointers.values());
                    const dist = Math.hypot(pts[0].x - pts[1].x, pts[0].y - pts[1].y);
                    setZoom(pinchZoomStart * (dist / pinchStart));
                    return;
                }
                if (!dragging) return;
                crop = this._clampCrop(img, VIEW, {
                    zoom: crop.zoom,
                    x: crop.x + (x - lastX),
                    y: crop.y + (y - lastY)
                });
                lastX = x; lastY = y;
                draw();
            };

            const endPointer = (id) => {
                activePointers.delete(id);
                if (activePointers.size < 2) pinchStart = 0;
                if (activePointers.size === 0) { dragging = false; view.style.cursor = 'grab'; }
            };

            // Tracked so the window-level listeners come off again when the dialog closes.
            const bound = [];
            const on = (target, type, fn, opts) => {
                target.addEventListener(type, fn, opts);
                bound.push([target, type, fn, opts]);
            };

            if (window.PointerEvent) {
                on(view, 'pointerdown', (e) => {
                    // Stops the browser starting a text selection or image drag instead,
                    // which on desktop swallows the rest of the gesture.
                    e.preventDefault();
                    // preventDefault also suppresses the focus that a click would give,
                    // and focus is what the arrow-key panning below needs.
                    view.focus();
                    try { view.setPointerCapture(e.pointerId); } catch (err) { /* best effort */ }
                    beginPointer(e.pointerId, e.clientX, e.clientY);
                });
                on(window, 'pointermove', (e) => movePointer(e.pointerId, e.clientX, e.clientY));
                on(window, 'pointerup', (e) => endPointer(e.pointerId));
                on(window, 'pointercancel', (e) => endPointer(e.pointerId));
            } else {
                // Older TV browsers have no Pointer Events at all.
                on(view, 'mousedown', (e) => { e.preventDefault(); beginPointer('mouse', e.clientX, e.clientY); });
                on(window, 'mousemove', (e) => movePointer('mouse', e.clientX, e.clientY));
                on(window, 'mouseup', () => endPointer('mouse'));

                on(view, 'touchstart', (e) => {
                    e.preventDefault();
                    Array.prototype.forEach.call(e.changedTouches, t => beginPointer(t.identifier, t.clientX, t.clientY));
                }, { passive: false });
                on(window, 'touchmove', (e) => {
                    if (!activePointers.size) return;
                    // Without this the page scrolls under the finger instead of panning.
                    e.preventDefault();
                    Array.prototype.forEach.call(e.changedTouches, t => movePointer(t.identifier, t.clientX, t.clientY));
                }, { passive: false });
                const endTouch = (e) => Array.prototype.forEach.call(e.changedTouches, t => endPointer(t.identifier));
                on(window, 'touchend', endTouch);
                on(window, 'touchcancel', endTouch);
            }

            // D-pad / keyboard. A television has no pointer at all, so this is the only way
            // in on the clients that need the avatar library most.
            view.addEventListener('keydown', (e) => {
                const step = 12;
                let handled = true;
                switch (e.key) {
                    case 'ArrowLeft':  crop = this._clampCrop(img, VIEW, { zoom: crop.zoom, x: crop.x + step, y: crop.y }); break;
                    case 'ArrowRight': crop = this._clampCrop(img, VIEW, { zoom: crop.zoom, x: crop.x - step, y: crop.y }); break;
                    case 'ArrowUp':    crop = this._clampCrop(img, VIEW, { zoom: crop.zoom, x: crop.x, y: crop.y + step }); break;
                    case 'ArrowDown':  crop = this._clampCrop(img, VIEW, { zoom: crop.zoom, x: crop.x, y: crop.y - step }); break;
                    case '+': case '=': setZoom(parseFloat(zoomInput.value) + 0.2); break;
                    case '-': case '_': setZoom(parseFloat(zoomInput.value) - 0.2); break;
                    // The arrows are spent on panning here, so OK is the way onward. A
                    // remote has nothing else to leave the picture with.
                    case 'Enter': case ' ':
                        e.preventDefault();
                        dialog.querySelector('#profiles-crop-save').focus();
                        return;
                    default: handled = false;
                }
                if (handled) { e.preventDefault(); draw(); }
            });

            const close = () => {
                bound.forEach(([target, type, fn, opts]) => target.removeEventListener(type, fn, opts));
                bound.length = 0;
                dialog.remove();
            };
            dialog.querySelector('#profiles-crop-cancel').addEventListener('click', close);
            dialog.querySelector('#profiles-crop-save').addEventListener('click', () => {
                const spec = this.imageSpec();
                const thumbCanvas = this._cropCanvas(img, VIEW, crop, spec.thumbSize);

                // Read from the cropped result, not the source. Cropping into the opaque
                // middle of a cut-out leaves a picture with nothing transparent about it,
                // and the background decision has to describe what will actually be shown.
                // preferPng stays on the source, where being over-eager costs only bytes.
                const cutout = this._alphaProfile(thumbCanvas).cutout;

                const image = this.renderCrop(img, VIEW, crop, spec.masterSize, preferPng);
                const thumb = preferPng
                    ? thumbCanvas.toDataURL('image/png')
                    : thumbCanvas.toDataURL('image/jpeg', spec.jpegQuality);
                close();
                onDone({ image: image, thumb: thumb, cutout: cutout });
            });

            setTimeout(() => view.focus(), 50);
        },

        /// Fetches the administrator's avatar library. Resolves to a safe empty shape on
        /// failure so a picker can always render.
        fetchAvatarLibrary: function (apiClient, token) {
            return fetch(apiClient.getUrl('plugins/homestead/avatars'), {
                cache: 'no-store',
                headers: this.getAuthHeaders(token)
            })
            .then(res => res.ok ? res.json() : Promise.reject(new Error('unavailable')))
            .then(data => {
                // The administrator's picture quality rides along with the avatar list,
                // because every picker that could save a picture has already asked for it.
                this._imageSpec = this.parseImageSpec(data.image || data.Image);
                return data;
            })
            .then(data => ({
                allowCustomUploads: (data.allowCustomUploads !== undefined ? data.allowCustomUploads : data.AllowCustomUploads) !== false,
                avatars: (data.avatars || data.Avatars || []).map(a => ({
                    id: a.id || a.Id,
                    displayName: a.displayName || a.DisplayName || '',
                    url: a.url || a.Url,
                    thumbUrl: a.thumbUrl || a.ThumbUrl,
                    // 1.1.0: Starkfin's built-in avatars carry their group (the picker's heading).
                    isStarter: (a.isStarter !== undefined ? a.isStarter : a.IsStarter) === true,
                    group: a.group || a.Group || '',
                    // 1.1.18: a built-in cartoon's own background, its profile's colour.
                    color: HEX_COLOR_RE.test(a.color || a.Color || '') ? (a.color || a.Color) : null
                }))
            }))
            .catch(() => ({ allowCustomUploads: true, avatars: [] }));
        },

        /// Renders the profile-picture block. Shared by the create and edit forms so the two
        /// cannot drift — they already carried near-identical copies of the old upload UI.
        ///
        /// `prefix` namespaces the element ids ('create' or 'edit').
        /// `transparency` opts this picker into the cut-out background (issue #23): null or
        /// omitted means the form is not offering it. Otherwise { enabled: bool, color }:
        /// whether the saved picture has no background, and the profile's colour.
        ///
        /// 1.1.18 (owner, 12 Dec): no colour swatches and no "No background" box, as in the
        /// apps. A built-in cartoon brings its own colour; a letter has the default; an upload
        /// keeps the profile's colour, and whether it is cut out is still detected.
        renderAvatarPicker: function (prefix, library, currentImage, currentColor, transparency) {
            const supportsTransparent = !!transparency;
            const currentTransparent = supportsTransparent && !!transparency.enabled;
            const hasLibrary = library.avatars.length > 0;
            const preview = currentImage ? avatarInner(currentImage, '+', /* useThumb */ true) : '+';
            // 1.1.18: a profile's avatar says "avatar".
            const buttonLabel = currentImage ? t('avatar.changeAvatar') : t('avatar.chooseAvatar');

            // One avatar button. The picker marks the chosen one (aria-pressed) and moves
            // the ring to it.
            const item = (a) => `
                            <button type="button" class="avatar-library-item" tabindex="0" aria-pressed="false"
                                    data-id="${escapeHtml(a.id)}" data-url="${escapeHtml(a.url)}" ${a.isStarter ? 'data-builtin="1"' : ''}${a.color && HEX_COLOR_RE.test(a.color) ? ` data-color="${a.color}"` : ''}
                                    title="${escapeHtml(a.displayName)}"
                                    aria-label="${escapeHtml(a.displayName) || t('avatar.avatarLabel')}">
                                <img src="${safeImageSrc(a.thumbUrl)}" alt="" loading="lazy" />
                            </button>`;
            // Starkfin's built-in avatars under their group headings (no counts), in the
            // shared set's order (avatar picker spec, 7 Dec); the administrator's own
            // pictures under "From this server".
            const groupLabel = (g) => {
                const key = 'avatar.group' + String(g || '').replace(/[^A-Za-z]/g, '');
                const label = t(key);
                return label && label !== key ? label : escapeHtml(g);
            };
            const own = library.avatars.filter(a => !a.isStarter);
            const groups = [];
            library.avatars.filter(a => a.isStarter).forEach(a => {
                let g = groups.find(x => x.name === a.group);
                if (!g) groups.push(g = { name: a.group, items: [] });
                g.items.push(a);
            });
            const libraryHtml = hasLibrary ? `
                ${groups.map(g => `
                <div class="picture-source-block">
                    <h3 class="picture-source-title picture-group-title">${groupLabel(g.name)}</h3>
                    <div class="avatar-library-grid">${g.items.map(item).join('')}
                    </div>
                </div>`).join('')}
                ${own.length ? `
                <div class="picture-source-block">
                    <h3 class="picture-source-title">${t('avatar.fromThisServer')}</h3>
                    <div class="avatar-library-grid">${own.map(item).join('')}
                    </div>
                </div>` : ''}
            ` : '';

            // The upload control disappears entirely when the administrator has locked
            // avatars to the library — a disabled button people cannot use is just noise.
            const uploadHtml = library.allowCustomUploads ? `
                <div class="picture-source-block">
                    <div class="picture-source-title">${t('avatar.fromThisDevice')}</div>
                    <label for="${prefix}-profile-image-file" id="${prefix}-profile-image-label" class="profiles-btn btn-secondary image-upload-btn" tabindex="0">
                        <span class="material-icons" style="font-size: 1.25rem;">photo_camera</span>
                        <span>${t('avatar.uploadPicture')}</span>
                    </label>
                    <input type="file" id="${prefix}-profile-image-file" accept="image/jpeg,image/png,image/webp,image/gif,image/avif,image/bmp" style="display: none;" />
                    <div class="form-hint" style="margin: 0;">${t('avatar.uploadHint')}</div>
                </div>
            ` : `
                <div class="form-hint" style="margin: 0; min-width: 0;">
                    ${t('avatar.adminLimited')}
                </div>
            `;

            // A pasted URL was the odd one out among the ways of setting a picture: it
            // could not be cropped, nothing was copied onto the server, and the avatar
            // broke the day the far end went away — with no sign here that it had. Every
            // other path ends in a file this server owns.

            // A dialog (avatar picker spec, 7 Dec): the current picture, Surprise me, the
            // groups, the administrator's pictures and an upload, and Done.
            const surprise = groups.length ? `<button type="button" id="${prefix}-surprise" class="profiles-btn btn-secondary picture-surprise">
                                    <span class="material-icons" aria-hidden="true" style="font-size: 1.2rem;">casino</span>
                                    <span>${t('avatar.surpriseMe')}</span>
                                </button>` : '';

            // Remove is rendered here rather than by the edit form, so the two actions are
            // the same size and sit together. It was a third-height button hanging under
            // the row, which read as belonging to whatever came next.
            return `
                <div class="form-group">
                    <label>${t('avatar.profilePicture')}</label>
                    <div class="profile-image-upload-container" style="display: flex; flex-direction: column; gap: var(--jpf-gap);">
                        <div class="image-upload-row">
                            <div id="${prefix}-image-upload-preview" class="image-upload-preview${
                                currentImage && currentTransparent ? ' is-transparent' : ''
                            }" style="${avatarFaceCss(currentColor, !!(currentImage && currentTransparent))}">${preview}</div>
                            <div class="image-upload-actions">
                                <button type="button" id="${prefix}-change-picture" class="profiles-btn btn-secondary image-upload-btn picture-change-btn"
                                        aria-haspopup="dialog" aria-controls="${prefix}-picture-sources">
                                    <span class="material-icons" id="${prefix}-change-picture-icon" aria-hidden="true" style="font-size: 1.25rem;">face</span>
                                    <span id="${prefix}-change-picture-label">${buttonLabel}</span>
                                </button>
                                <button type="button" id="${prefix}-clear-profile-image-btn" class="profiles-btn btn-secondary image-upload-btn picture-remove-btn"
                                        style="display: ${currentImage ? 'inline-flex' : 'none'};">
                                    <span class="material-icons" style="font-size: 1.25rem;">delete_outline</span>
                                    <span>${t('common.remove')}</span>
                                </button>
                            </div>
                        </div>
                        <div id="${prefix}-picture-sources" class="picture-sources picture-dialog-backdrop" role="dialog" aria-modal="true" aria-labelledby="${prefix}-picture-title">
                            <div class="jpf-dialog picture-dialog">
                                <div class="picture-dialog-head">
                                    <div id="${prefix}-picture-dialog-preview" class="image-upload-preview picture-dialog-preview" style="${avatarFaceCss(currentColor, false)}">${preview}</div>
                                    <div class="picture-dialog-heading">
                                        <h2 class="jpf-dialog-title" id="${prefix}-picture-title">${t('avatar.chooseAvatar')}</h2>
                                        ${surprise}
                                    </div>
                                </div>
                                <div class="picture-dialog-body">
                                    ${libraryHtml}
                                    ${uploadHtml}
                                </div>
                                <div class="jpf-actions jpf-actions-end">
                                    <button type="button" id="${prefix}-picture-done" class="profiles-btn btn-primary">${t('common.done')}</button>
                                </div>
                            </div>
                        </div>
                        <div id="${prefix}-image-error" style="display:none; color:var(--jpf-danger); font-size:0.82rem; font-weight:600; line-height:1.45;"></div>
                    </div>
                </div>
            `;
        },

        /// Wires the picker up. Returns an accessor for the chosen image so the caller can
        /// read it at save time without tracking the state itself.
        /// `transparency` must match what was passed to renderAvatarPicker — see there.
        initAvatarPicker: function (container, prefix, library, initialImage, onPreviewChange, transparency) {
            const initialTransparent = !!transparency && !!transparency.enabled;
            // libraryId is set instead of image/thumb when the picture comes from the
            // library on a locked-down server: the server copies the file itself, which is
            // the only form of the choice it can actually verify.
            // 1.1.18: the colour the profile has now. An upload keeps it; a built-in cartoon
            // brings its own; no picture is the default.
            const baseColor = transparency && HEX_COLOR_RE.test(transparency.color || '') ? transparency.color : DEFAULT_AVATAR_COLOR;
            const state = {
                image: initialImage || null,
                thumb: null,
                libraryId: null,
                // Only meaningful while a picture is set. With no picture the colour is
                // the entire background, so there is nothing to make transparent.
                transparent: !!(initialImage && initialTransparent),
                color: baseColor
            };

            const previewEl = container.querySelector(`#${prefix}-image-upload-preview`);
            const errEl = container.querySelector(`#${prefix}-image-error`);
            const fileInput = container.querySelector(`#${prefix}-profile-image-file`);
            const fileLabel = container.querySelector(`#${prefix}-profile-image-label`);
            const removeBtn = container.querySelector(`#${prefix}-clear-profile-image-btn`);
            const buttonLabel = container.querySelector(`#${prefix}-change-picture-label`);

            const showError = (message) => {
                if (!errEl) return;
                errEl.textContent = message;
                errEl.style.display = message ? 'block' : 'none';
            };

            /// The colour that will be saved (1.1.18: follows the avatar, see above).
            const currentColor = () => safeColor(state.color);

            /// Paints the preview: its colour (none for a cut-out picture) and the letter's ink.
            const applyTransparency = () => {
                if (!previewEl) return;
                previewEl.classList.toggle('is-transparent', state.transparent);
                previewEl.style.backgroundColor = state.transparent ? 'transparent' : currentColor();
                const ink = state.transparent ? '#ffffff' : avatarInkFor(currentColor());
                previewEl.style.color = ink;
                previewEl.style.textShadow = ink === '#000000' ? 'none' : '';
            };

            // The dialog's ring and header follow every change (set further down).
            let markChosen = () => {};
            const setPreview = (src) => {
                markChosen();
                if (!previewEl) return;
                previewEl.style.position = 'relative';
                previewEl.innerHTML = src ? avatarInner(src, '+', /* useThumb */ true) : '+';
                // Removing is only an option while there is something to remove. Driven
                // from here so it is right on the first paint too — setPreview runs once
                // at init.
                if (removeBtn) removeBtn.style.display = src ? 'inline-flex' : 'none';
                // 1.1.18: "Change avatar" once there is one, "Choose avatar" before.
                if (buttonLabel) {
                    buttonLabel.textContent = src ? t('avatar.changeAvatar') : t('avatar.chooseAvatar');
                }
                if (typeof onPreviewChange === 'function') onPreviewChange(src);
            };
            setPreview(state.image);
            applyTransparency();

            // The ways of choosing a picture are collapsed behind one button. Every id
            // the handlers below bind to still exists — they have only moved inside the
            // panel — so nothing else in this function changes.
            const sourcesEl = container.querySelector(`#${prefix}-picture-sources`);
            const changeBtn = container.querySelector(`#${prefix}-change-picture`);
            const asDialog = !!(sourcesEl && sourcesEl.classList && sourcesEl.classList.contains('picture-dialog-backdrop'));
            const dialogPreview = container.querySelector(`#${prefix}-picture-dialog-preview`);
            const items = () => Array.prototype.slice.call(container.querySelectorAll('.avatar-library-item'))
                .filter(b => !sourcesEl || !sourcesEl.contains || sourcesEl.contains(b));
            // The chosen one carries the ring (aria-pressed); the dialog's header shows it.
            markChosen = () => {
                items().forEach(b => b.setAttribute('aria-pressed', String(!!state.libraryId && b.getAttribute('data-id') === state.libraryId)));
                if (dialogPreview) {
                    dialogPreview.innerHTML = state.image ? avatarInner(state.image, '+', /* useThumb */ true) : '+';
                    dialogPreview.style.backgroundColor = state.transparent ? 'transparent' : currentColor();
                    dialogPreview.style.color = avatarInkFor(currentColor());
                }
            };
            // why the dialog last closed ('done', 'escape', 'backdrop'), recorded
            // before it closes, so whoever watches it close reads the reason with no dependence
            // on the order of click listeners (a browser runs microtasks, and so a
            // MutationObserver, between two listeners of one real click).
            let closedBy = null;
            // 1.1.18: the form scrolls in a masked box, and a mask clips everything inside it,
            // this fixed dialog included (its top was cut off under the page title). The mask
            // is lifted while the dialog is open.
            const maskedForm = () => (sourcesEl && sourcesEl.closest ? sourcesEl.closest('.create-profile-container') : null);
            const closeDialog = (why) => {
                if (!asDialog) return;
                closedBy = why || null;
                sourcesEl.classList.remove('is-open');
                sourcesEl.classList.remove(this.TRAP_SURFACE_CLASS);
                const form = maskedForm();
                if (form) form.classList.remove('jpf-picture-open');
                if (changeBtn) changeBtn.focus();
            };
            if (sourcesEl && changeBtn) {
                changeBtn.addEventListener('click', () => {
                    if (!asDialog) return;
                    closedBy = null;
                    markChosen();
                    sourcesEl.classList.add('is-open');
                    sourcesEl.classList.add(this.TRAP_SURFACE_CLASS);
                    const form = sourcesEl.closest ? sourcesEl.closest('.create-profile-container') : null;
                    if (form) form.classList.add('jpf-picture-open');
                    // 1.1.18 (owner): the dialog opens at its top, with the current avatar and
                    // Surprise me in sight, not scrolled down to the chosen one. Focus starts
                    // there too, so a remote's first press doesn't jump back down.
                    const top = container.querySelector(`#${prefix}-surprise`) || items()[0];
                    if (top) top.focus({ preventScroll: true });
                    [sourcesEl, sourcesEl.querySelector && sourcesEl.querySelector('.picture-dialog'),
                        sourcesEl.querySelector && sourcesEl.querySelector('.picture-dialog-body')]
                        .forEach(el => { if (el) el.scrollTop = 0; });
                });
            }
            if (asDialog) {
                const done = container.querySelector(`#${prefix}-picture-done`);
                if (done) done.addEventListener('click', () => closeDialog('done'));
                sourcesEl.addEventListener('keydown', (e) => {
                    if (e.key === 'Escape' && !document.getElementById('profiles-crop-dialog')) { e.preventDefault(); e.stopPropagation(); closeDialog('escape'); }
                });
                // A click on the backdrop, outside the panel, closes it as Done does.
                sourcesEl.addEventListener('click', (e) => { if (e.target === sourcesEl) closeDialog('backdrop'); });
            }
            // Surprise me: a random built-in avatar other than the current one.
            const surpriseBtn = container.querySelector(`#${prefix}-surprise`);
            if (surpriseBtn) {
                surpriseBtn.addEventListener('click', () => {
                    const choices = items().filter(b => b.getAttribute('data-builtin') === '1' && b.getAttribute('data-id') !== state.libraryId);
                    if (!choices.length) return;
                    const pickBtn = choices[Math.floor(Math.random() * choices.length)];
                    pickBtn.click();
                    pickBtn.focus();
                });
            }

            const applyCropped = (result) => {
                state.image = result.image;
                state.thumb = result.thumb;
                state.libraryId = null;
                // 1.1.18: an upload keeps the profile's colour.
                state.color = baseColor;
                setPreview(result.image);
                // A new picture re-answers the question, so detection wins here even if
                // the user had overridden it for the previous one — the override was
                // about a picture that is no longer set.
                state.transparent = !!result.cutout;
                applyTransparency();
                showError('');
                if (fileInput) fileInput.value = '';
            };

            // Label doubles as the file trigger so it can be focused by D-pad.
            if (fileLabel && fileInput) {
                fileLabel.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); fileInput.click(); }
                });
            }

            if (fileInput) {
                fileInput.addEventListener('change', (e) => {
                    const file = e.target.files && e.target.files[0];
                    if (!file) return;
                    showError('');
                    this.loadImageFromFile(file)
                        .then(img => this.showCropDialog(img, applyCropped))
                        .catch(err => {
                            showError(err.message);
                            fileInput.value = '';
                        });
                });
            }

            items().forEach(btn => {
                const pick = () => {
                    showError('');

                    // On a locked-down server the crop step is skipped and the id is sent
                    // instead. Cropping would produce a data payload indistinguishable from
                    // an upload, which is exactly what that server has chosen to refuse.
                    //
                    // Starkfin's built-in avatars (ids starter-...) always go by id too, so the
                    // server stores the PNG byte for byte: the Starkfin apps recognise a picture
                    // they may replace by the SHA-256 of the server's original, and a crop would
                    // re-encode it.
                    const builtIn = /^starter-/.test(btn.getAttribute('data-id') || '');
                    if (!library.allowCustomUploads || builtIn) {
                        state.image = btn.getAttribute('data-url');
                        state.thumb = null;
                        state.libraryId = btn.getAttribute('data-id');
                        // 1.1.18: a cartoon brings its own colour, as in the apps; any other
                        // library picture keeps the profile's. Painted now, before the
                        // cut-out check below comes back (the cartoons are opaque).
                        const own = btn.getAttribute('data-color');
                        state.color = HEX_COLOR_RE.test(own || '') ? own : baseColor;
                        state.transparent = false;
                        setPreview(state.image);
                        applyTransparency();

                        // No crop step on this path, so there is no cropped canvas to read
                        // and the source has to be fetched again to be sampled. Same
                        // origin — it is our own avatar endpoint — so the canvas is not
                        // tainted. Detection is best-effort: a failure just leaves the
                        // colour painted, which is the old behaviour.
                        const pickedUrl = state.image;
                        this.loadImageFromUrl(pickedUrl)
                            .then(img => {
                                // The user may have picked something else while this was
                                // in flight; a late answer must not overwrite it.
                                if (state.image !== pickedUrl) return;
                                state.transparent = this._alphaProfile(img).cutout;
                                applyTransparency();
                            })
                            .catch(() => { /* leave the colour on */ });
                        return;
                    }

                    // Full size, not the thumbnail — this is about to be re-cropped, and
                    // cropping a 128px source would produce a soft avatar.
                    this.loadImageFromUrl(btn.getAttribute('data-url'))
                        .then(img => this.showCropDialog(img, applyCropped))
                        .catch(err => showError(err.message));
                };
                btn.addEventListener('click', (e) => { e.preventDefault(); pick(); });
                btn.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pick(); }
                });
            });

            // Empty string, not null: the server reads that as "delete the picture",
            // whereas null means "leave it alone".
            const clearPicture = () => {
                state.image = '';
                state.thumb = null;
                state.libraryId = null;
                // With no picture the colour is the whole background. Leaving this set
                // would save a profile whose avatar is a transparent square.
                state.transparent = false;
                // 1.1.18: a letter avatar has the default colour, as the apps give it.
                state.color = DEFAULT_AVATAR_COLOR;
                setPreview(null);
                applyTransparency();
                if (fileInput) fileInput.value = '';
            };

            if (removeBtn) removeBtn.addEventListener('click', clearPicture);

            return {
                get: () => ({
                    image: state.image,
                    thumb: state.thumb,
                    libraryId: state.libraryId,
                    transparent: state.transparent,
                    // 1.1.18: the avatar colour to save.
                    color: safeColor(state.color)
                }),
                clear: clearPicture,
                setError: showError,
                /// why the dialog last closed: 'done', 'escape', 'backdrop', or null.
                closedBy: () => closedBy
            };
        },

        showAddProfileModal: function () {
            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState) return;

            const ticket = this.beginNavigation();

            // Everything this form needs is account-wide, so it is usually already
            // cached from the prefetch that ran when the overlay opened. The main
            // account's own age limit decides which limits it can give.
            Promise.all([this.fetchSharedFormData(apiClient, masterState), this.fetchMainLimit(apiClient, masterState)])
            .then(([shared, mainLimit]) => [shared.libraries, shared.libraryTags, shared.avatarLibrary, shared.ratings, mainLimit])
            .then(([libraries, libraryTags, avatarLibrary, ratings, mainLimit]) => {
                if (!this.navIsCurrent(ticket)) return;
                const normalizedLibs = (libraries || []).map(lib => ({
                    id: lib.id || lib.Id,
                    name: lib.name || lib.Name,
                    collectionType: lib.collectionType || lib.CollectionType
                }));
                // Re-rendering the modal orphans any listeners the previous form owned.
                this.clearManagedDocumentListeners();
                const content = document.querySelector('.profiles-modal-content');
                // ── Section 1: who this profile is ──────────────────────────────
                const createAppearance = `
                    <div class="form-group">
                        <label for="create-name-input">${t('profileForm.profileName')}</label>
                        <input type="text" id="create-name-input" maxlength="32" placeholder="${t('profileForm.namePlaceholder')}" required />
                    </div>
                    ${this.renderProfileTypePicker('create', null)}
                    ${this.renderAvatarPicker('create', avatarLibrary, null, DEFAULT_AVATAR_COLOR, { enabled: false, color: DEFAULT_AVATAR_COLOR })}
                `;

                // ── Section 2: getting into this profile ────────────────────────
                const createSecurity = `
                    <div class="form-group">
                        <label for="create-pin-input">${t('profileForm.pin')}</label>
                        <input type="text" id="create-pin-input" maxlength="4" pattern="[0-9]*" inputmode="numeric" placeholder="${t('profileForm.pinPlaceholderEmpty')}" autocomplete="one-time-code" data-1p-ignore data-lpignore="true" data-bwignore data-protonpass-ignore="true" />
                    </div>
                    <div class="form-group">
                        <label class="library-check-label" style="display: inline-flex; align-items: center; gap: 0.5rem; cursor: pointer; user-select: none;">
                            <input type="checkbox" id="create-local-bypass-checkbox" ${this.lanPinBypassAllowed ? '' : 'disabled'} style="cursor: pointer; accent-color: var(--jpf-accent);" />
                            <span>${t('profileForm.bypassPinLan')}</span>
                        </label>
                        <div class="form-hint">${this.lanPinBypassAllowed ? t('profileForm.bypassPinHint') : t('profileForm.bypassPinOffHint')}</div>
                    </div>
                    <div class="form-group">
                        <label for="create-lockout-select">${t('profileForm.autoLock')}</label>
                        <select id="create-lockout-select">
                            <option value="0">${t('profileForm.lockoutNever')}</option>
                            <option value="1">${t('profileForm.lockout1Min')}</option>
                            <option value="5" selected>${t('profileForm.lockout5MinDefault')}</option>
                            <option value="10">${t('profileForm.lockout10Min')}</option>
                            <option value="20">${t('profileForm.lockout20Min')}</option>
                            <option value="30">${t('profileForm.lockout30Min')}</option>
                            <option value="60">${t('profileForm.lockout1Hour')}</option>
                        </select>
                        <div class="form-hint">${t('profileForm.autoLockHintCreate')}</div>
                    </div>
                `;

                // ── Section 3: what this profile can browse ─────────────────────
                // All libraries or Selected libraries, neither chosen;
                // the list only under Selected. With no library to tick, All is the only
                // choice and is shown as chosen.
                const onlyAll = normalizedLibs.length === 0;
                const libraryChoice = (value, icon, title, body) => `
                            <div class="library-choice-option jpf-choice focusable" data-choice="${value}" tabindex="0" role="radio"
                                 aria-checked="${onlyAll && value === 'all'}">
                                <span class="material-icons jpf-choice-icon" aria-hidden="true">${icon}</span>
                                <div style="flex: 1 1 auto; min-width: 0;">
                                    <div style="font-weight: 700; font-size: 1rem; margin-bottom: 4px;">${title}</div>
                                    <div style="font-size: 0.85rem; color: var(--jpf-text-2); line-height: 1.5;">${body}</div>
                                </div>
                            </div>`;
                const createLibraries = `
                    <div class="form-group" id="create-libraries-group">
                        <label id="create-libraries-label">${t('profileForm.enabledLibraries')}</label>
                        <div role="radiogroup" aria-labelledby="create-libraries-label" style="display: flex; flex-direction: column; gap: var(--jpf-gap);">
                            ${libraryChoice('all', 'video_library', t('profileForm.allLibraries'), t('profileForm.allLibrariesHint'))}
                            ${onlyAll ? '' : libraryChoice('selected', 'checklist', t('profileForm.selectedLibraries'), t('profileForm.selectedLibrariesHint'))}
                        </div>
                        <div class="library-checklist" id="create-library-list" style="display: none; margin-top: var(--jpf-gap);">
                            ${normalizedLibs.map(lib => `
                                <label class="library-check-label">
                                    <input type="checkbox" class="library-checkbox" value="${escapeHtml(String(lib.id))}" />
                                    <span>${escapeHtml(lib.name)}</span>
                                </label>
                            `).join('')}
                        </div>
                    </div>
                `;

                // ── Section 4: limits applied on top of the libraries above ─────
                const createRestrictions = `

                    ${this.renderRatingSelect('create', null, ratings, { mainLimit: mainLimit })}
                    ${this.renderTagSection('create', libraryTags, null)}
                `;

                content.innerHTML = `
                    <h1 class="profiles-title">${t('profileForm.createTitle')}</h1>
                    <div class="create-profile-container is-two-col">
                        <div class="form-col">
                            ${this.renderSection('person', t('profileForm.sectionProfileTitle'), t('profileForm.sectionProfileSubtitle'), createAppearance)}
                            ${this.renderSection('lock', t('profileForm.sectionSecurityTitle'), t('profileForm.sectionSecuritySubtitle'), createSecurity)}
                        </div>
                        <div class="form-col">
                            ${this.renderSection('video_library', t('profileForm.libraries'), t('profileForm.sectionLibrariesSubtitle'), createLibraries)}
                            ${this.renderSection('shield', t('profileForm.sectionRestrictionsTitle'), t('profileForm.sectionRestrictionsSubtitle'), createRestrictions)}
                        </div>

                        <div class="profile-dialog-actions jpf-actions">
                            <button id="create-cancel-btn" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                            <!-- in the button bar, which stays in sight, so what Create
                                 says is missing is read where it was pressed. -->
                            <div id="create-error-msg" class="form-error create-error-inline" role="alert" style="display:none;"></div>
                            <button id="create-submit-btn" class="profiles-btn btn-primary">${t('common.create')}</button>
                        </div>
                    </div>
                `;

                // 1.1.18: the colour follows the avatar (initAvatarPicker), as in the apps.
                const avatarPicker = this.initAvatarPicker(
                    content, 'create', avatarLibrary, null, null, { enabled: false, color: DEFAULT_AVATAR_COLOR });
                // A random built-in avatar no one else in the household uses, preselected
                // (1.1.1), as in the apps' Add profile.
                this.fetchAvatarSuggestion(masterState.token).then(id => {
                    if (!this.navIsCurrent(ticket) || avatarPicker.get().image) return;
                    this._preselectAvatar(content, id);
                });

                // With no picture chosen, the preview shows the profile's initial — so it
                // has to follow what is being typed into the name field.
                const previewDiv = document.getElementById('create-image-upload-preview');
                const nameInput = document.getElementById('create-name-input');
                if (nameInput && previewDiv) {
                    nameInput.addEventListener('input', () => {
                        if (avatarPicker.get().image) return;
                        const nameVal = nameInput.value.trim();
                        previewDiv.innerHTML = nameVal ? escapeHtml(nameVal.charAt(0).toUpperCase()) : '+';
                    });
                }

                // All libraries or Selected libraries: the list follows the choice.
                const libraryRows = Array.prototype.slice.call(content.querySelectorAll('.library-choice-option'));
                const libraryList = document.getElementById('create-library-list');
                const libraryChoiceNow = () => {
                    const on = libraryRows.find(r => r.getAttribute('aria-checked') === 'true');
                    return on ? on.getAttribute('data-choice') : null;
                };
                const pickLibraryChoice = (row) => {
                    libraryRows.forEach(r => r.setAttribute('aria-checked', String(r === row)));
                    if (libraryList) libraryList.style.display = libraryChoiceNow() === 'selected' ? '' : 'none';
                };
                libraryRows.forEach(row => {
                    row.addEventListener('click', () => pickLibraryChoice(row));
                    row.addEventListener('keydown', (e) => {
                        if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); pickLibraryChoice(row); }
                    });
                });

                document.getElementById('create-submit-btn').addEventListener('click', () => {
                    const name = document.getElementById('create-name-input').value.trim();
                    const pin = document.getElementById('create-pin-input').value;
                    const ratingSelect = document.getElementById('create-rating-select');
                    const rating = ratingSelect.value;
                    const lockoutMinutes = parseInt(document.getElementById('create-lockout-select').value, 10);
                    const bypassCb = document.getElementById('create-local-bypass-checkbox');
                    // A disabled box sends nothing, so the stored flag is never overwritten.
                    const bypassPin = bypassCb.disabled ? undefined : bypassCb.checked;
                    
                    const checkedLibs = [];
                    content.querySelectorAll('.library-checkbox:checked').forEach(cb => {
                        // Only an id. A library listed without one gave its checkbox the
                        // value "undefined", and that one entry failed the whole create.
                        if (isGuidLike(cb.value)) checkedLibs.push(cb.value);
                    });


                    const typeRowsForFocus = () => Array.prototype.slice.call(content.querySelectorAll('.profile-type-option'))
                        .filter(r => r.getAttribute('data-prefix') === 'create');
                    const showCreateError = (msg) => {
                        const el = document.getElementById('create-error-msg');
                        if (el) { el.textContent = msg; el.style.display = 'block'; }
                    };

                    // Create stays enabled; with the name or a choice
                    // missing it says which, in one sentence in the form's order (Starkfin-other's
                    // wording), and focus moves to the first of them.
                    const profileType = this.readProfileType(content, 'create');
                    const libraryChoice = libraryChoiceNow();
                    const missing = [];
                    if (!profileType) {
                        missing.push([t('profileForm.missingType'), typeRowsForFocus()[0]]);
                    }
                    if (!libraryChoice) {
                        missing.push([t('profileForm.missingLibraries'), libraryRows[0]]);
                    } else if (libraryChoice === 'selected' && !checkedLibs.length) {
                        missing.push([t('profileForm.missingOneLibrary'), content.querySelectorAll('.library-checkbox')[0]]);
                    }
                    if (rating === 'choose') {
                        missing.push([t('profileForm.missingRating'), ratingSelect]);
                    }
                    if (!name || missing.length) {
                        const list = joinMissing(missing.map(m => m[0]));
                        showCreateError(!name
                            ? (missing.length ? t('profileForm.enterNameAndChoose', { list: list }) : t('profileForm.enterName'))
                            : t('profileForm.chooseMissing', { list: list }));
                        const first = !name ? document.getElementById('create-name-input') : missing[0][1];
                        if (first && typeof first.focus === 'function') first.focus();
                        return;
                    }

                    if (pin && !/^[0-9]{4}$/.test(pin)) {
                        showCreateError(t('profileForm.pinLengthCreate'));
                        return;
                    }

                    const createUrl = apiClient.getUrl('plugins/homestead/create');
                    fetch(createUrl, {
                        method: 'POST',
                        headers: this.jsonHeaders(masterState.token),
                        body: JSON.stringify({
                            profileName: name,
                            pin: pin,
                            avatarColor: avatarPicker.get().color,
                            maxParentalRating: rating || null,
                            // null is All libraries: every library the main account has,
                            // then and later. Selected sends the ticked ids (at least one).
                            enabledFolders: libraryChoice === 'selected' ? checkedLibs : null,
                            blockedTags: this.getTagEditorValues(content, 'create-blocked-tags'),
                            allowedTags: this.getTagEditorValues(content, 'create-allowed-tags'),
                            masterPin: this.masterPin,
                            lockoutMinutes: lockoutMinutes,
                            bypassPinOnLocalNetwork: bypassPin,
                            profileImage: avatarPicker.get().image,
                            profileImageThumb: avatarPicker.get().thumb,
                            avatarLibraryId: avatarPicker.get().libraryId,
                            transparentAvatar: avatarPicker.get().transparent,
                            profileType: profileType
                        })
                    })
                    .then(res => {
                        if (!res.ok) return res.text().then(serverText).then(text => { throw new Error(text); });
                        return res.json();
                    })
                    .then(() => {
                        this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token, /* forceRefresh */ true);
                    })
                    .catch(err => {
                        const el = document.getElementById('create-error-msg');
                        if (el) { el.textContent = err.message; el.style.display = 'block'; }
                    });
                });

                document.getElementById('create-cancel-btn').addEventListener('click', () => {
                    this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token);
                });
                this.bindProfileTypePicker(content, 'create');
                this.initTVCheckboxes(content);
                this.initTagEditors(content);
            });
        },

        showEditProfileModal: function (profile) {
            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState) return;

            const ticket = this.beginNavigation();

            // Users/{id} is the only one of the five that is about the profile you
            // clicked. The rest come from the account-wide cache.
            const userUrl = apiClient.getUrl(`Users/${profile.profileUserId}`);

            Promise.all([
                this.fetchSharedFormData(apiClient, masterState),
                fetch(userUrl, { headers: this.getAuthHeaders(masterState.token) }).then(res => res.json()),
                // 1.1.3: the plugin items the household's other browsers have seen, for Extra menu items.
                profile.isMaster ? Promise.resolve(null) : fetch(apiClient.getUrl('plugins/homestead/household/menu-items'), { headers: this.getAuthHeaders(masterState.token), cache: 'no-store' })
                    .then(res => (res.ok ? res.json() : null)).catch(() => null)
            ])
            .then(([shared, userDetails, menuItems]) => {
                this.mergeHouseholdMenuItems(menuItems);
                return [shared.libraries, userDetails, shared.libraryTags, shared.avatarLibrary, shared.ratings];
            })
            .then(([libraries, userDetails, libraryTags, avatarLibrary, ratings]) => {
                if (!this.navIsCurrent(ticket)) return;
                const normalizedLibs = (libraries || []).map(lib => ({
                    id: lib.id || lib.Id,
                    name: lib.name || lib.Name,
                    collectionType: lib.collectionType || lib.CollectionType
                }));
                const policy = userDetails.Policy || userDetails.policy || {};
                const blockedFolders = policy.BlockedMediaFolders || policy.blockedMediaFolders || [];
                const enableAll = policy.EnableAllFolders !== undefined ? policy.EnableAllFolders : (policy.enableAllFolders || false);
                const maxRating = policy.MaxParentalRating !== undefined ? policy.MaxParentalRating : (policy.maxParentalRating !== undefined ? policy.maxParentalRating : null);
                const currentLockout = profile.lockoutMinutes !== undefined ? profile.lockoutMinutes : 5;

                // Re-rendering the modal orphans any listeners the previous form owned.
                this.clearManagedDocumentListeners();
                const content = document.querySelector('.profiles-modal-content');

                const isSub = !profile.isMaster;

                // ── Section 1: who this profile is ──────────────────────────────
                const appearanceBody = `
                    <div class="form-group">
                        <label for="edit-name-input">${t('profileForm.profileName')}</label>
                        <input type="text" id="edit-name-input" maxlength="32" value="${escapeHtml(profile.profileName)}" ${profile.isMaster ? 'disabled style="opacity: 0.6"' : ''} required />
                        ${profile.isMaster ? `<div class="form-hint">${t('profileForm.masterNameHint')}</div>` : ''}
                    </div>
                    ${isSub ? this.renderProfileTypePicker('edit', profile.profileType || 'Full') : ''}
                    ${this.renderAvatarPicker('edit', avatarLibrary, profile.profileImage, profile.avatarColor, { enabled: !!profile.transparentAvatar, color: profile.avatarColor })}
                `;

                // ── Section 2: getting into this profile ────────────────────────
                // the kept main session is this account's, so on a
                // shared browser it is an administrator's sign-in.
                const securityBody = `
                    ${profile.isMaster && profile.isAdministrator ? `
                    <div class="form-hint" id="edit-admin-main-warning" role="note" style="color: var(--jpf-danger); font-weight: 600;">${t('profileForm.adminMainWarning')}</div>` : ''}
                    <div class="form-group">
                        <label for="edit-pin-input">${t('profileForm.pin')}</label>
                        <div class="pin-edit-group" style="display:flex; gap: var(--jpf-gap); flex-wrap: wrap;">
                            <input type="text" id="edit-pin-input" maxlength="4" pattern="[0-9]*" inputmode="numeric" placeholder="${profile.hasPin ? t('profileForm.pinPlaceholderNew') : t('profileForm.pinPlaceholderNone')}" autocomplete="one-time-code" data-1p-ignore data-lpignore="true" data-bwignore data-protonpass-ignore="true" style="flex:1; min-width: 160px;" />
                            ${profile.hasPin && !profile.isMaster ? `<button id="edit-clear-pin-btn" class="profiles-btn btn-secondary" style="padding:10px 15px;">${t('profileForm.clearPin')}</button>` : ''}
                        </div>
                        <div id="edit-pin-error" class="form-error" style="display:none; margin-top:8px;"></div>
                        <div class="form-hint">
                            ${profile.hasPin
                                ? (profile.isMaster ? t('profileForm.householdPinSetHint') : t('profileForm.pinIsSetHint'))
                                : t('profileForm.noPinSetHint')}
                        </div>
                        ${profile.isAdministrator ? `
                        <div class="form-hint" style="color: var(--jpf-danger); font-weight: 600;">
                            ${t('profileForm.pinAdminWarning')}
                        </div>` : ''}
                    </div>
                    <div class="form-group">
                        <label class="library-check-label" style="display: inline-flex; align-items: center; gap: 0.5rem; cursor: pointer; user-select: none;">
                            <input type="checkbox" id="edit-local-bypass-checkbox" ${profile.bypassPinOnLocalNetwork ? 'checked' : ''} ${profile.lanPinBypassAllowed ? '' : 'disabled'} style="cursor: pointer; accent-color: var(--jpf-accent);" />
                            <span>${t('profileForm.bypassPinLan')}</span>
                        </label>
                        <div class="form-hint">${profile.lanPinBypassAllowed ? t('profileForm.bypassPinHint') : t('profileForm.bypassPinOffHint')}</div>
                    </div>
                    <div class="form-group">
                        <label for="edit-lockout-select">${t('profileForm.autoLock')}</label>
                        <select id="edit-lockout-select">
                            <option value="0" ${currentLockout === 0 ? 'selected' : ''}>${t('profileForm.lockoutNever')}</option>
                            <option value="1" ${currentLockout === 1 ? 'selected' : ''}>${t('profileForm.lockout1Min')}</option>
                            <option value="5" ${currentLockout === 5 ? 'selected' : ''}>${t('profileForm.lockout5Min')}</option>
                            <option value="10" ${currentLockout === 10 ? 'selected' : ''}>${t('profileForm.lockout10Min')}</option>
                            <option value="20" ${currentLockout === 20 ? 'selected' : ''}>${t('profileForm.lockout20Min')}</option>
                            <option value="30" ${currentLockout === 30 ? 'selected' : ''}>${t('profileForm.lockout30Min')}</option>
                            <option value="60" ${currentLockout === 60 ? 'selected' : ''}>${t('profileForm.lockout1Hour')}</option>
                        </select>
                        <div class="form-hint">${t('profileForm.autoLockHintEdit')}</div>
                    </div>
                `;

                // ── Section 3: what this profile can browse ─────────────────────
                const librariesBody = `
                    <div class="form-group">
                        <div class="section-inline-header">
                            <label style="margin: 0;">${t('profileForm.libraries')}</label>
                            <label class="library-check-label" style="font-size: 0.85rem; color: var(--jpf-text-2); margin: 0; display: inline-flex; align-items: center; gap: 0.4rem;">
                                <input type="checkbox" id="edit-select-all-libraries" style="margin: 0; cursor: pointer; accent-color: var(--jpf-accent);" />
                                <span>${t('common.selectAll')}</span>
                            </label>
                        </div>
                        <div class="form-hint" style="margin: 0 0 8px 0;">
                            ${t('profileForm.librariesInheritHint')}
                        </div>
                        <div class="library-checklist" id="edit-library-list">
                            ${normalizedLibs.map(lib => {
                                const storedFolders = profile.enabledFolders;
                                let isChecked;
                                // "Every library" is saved as nothing ticked, so it is shown
                                // that way. Drawn with every box ticked, the next save would
                                // send them all and turn it into a fixed list.
                                if (profile.allLibraries) {
                                    isChecked = false;
                                } else if (storedFolders !== null && storedFolders !== undefined) {
                                    isChecked = storedFolders.some(id => this.normalizeGuid(id) === this.normalizeGuid(lib.id));
                                } else {
                                    isChecked = enableAll || !blockedFolders.some(bf => this.normalizeGuid(bf) === this.normalizeGuid(lib.id));
                                }
                                return `
                                    <label class="library-check-label">
                                        <input type="checkbox" class="library-checkbox" value="${escapeHtml(String(lib.id))}" ${isChecked ? 'checked' : ''} />
                                        <span>${escapeHtml(lib.name)}</span>
                                    </label>
                                `;
                            }).join('')}
                        </div>
                    </div>
                `;

                // ── Section 4: limits applied on top of the libraries above ─────
                const restrictionsBody = `

                    ${this.renderRatingSelect('edit', maxRating, ratings)}
                    ${this.renderTagSection('edit', libraryTags, profile)}
                `;

                content.innerHTML = `
                    <h1 class="profiles-title">${t('profileForm.editTitle')}</h1>
                    <div class="create-profile-container${isSub ? ' is-two-col' : ''}">
                        <div class="form-col">
                            ${this.renderSection('person', t('profileForm.sectionProfileTitle'), t('profileForm.sectionProfileSubtitle'), appearanceBody)}
                            ${this.renderSection('lock', t('profileForm.sectionSecurityTitle'), t('profileForm.sectionSecuritySubtitle'), securityBody)}
                        </div>
                        <div class="form-col">
                            ${isSub ? this.renderSection('video_library', t('profileForm.libraries'), t('profileForm.sectionLibrariesSubtitle'), librariesBody) : ''}
                            ${isSub ? this.renderSection('shield', t('profileForm.sectionRestrictionsTitle'), t('profileForm.sectionRestrictionsSubtitle'), restrictionsBody) : ''}
                            ${isSub && profile.profileType === 'Restricted' && this.canActAsMain() ? this.renderSection('tune',
                                t('manage.sectionTitle', { name: profile.profileName }),
                                t('manage.sectionSubtitle'),
                                `<p class="form-hint" style="margin-top:0;">${t('manage.changeSettingsHint', { name: escapeHtml(profile.profileName) })}</p>
                                 <button type="button" id="edit-manage-settings-btn" class="profiles-btn btn-secondary">${t('manage.changeSettings', { name: escapeHtml(profile.profileName) })}</button>
                                 <div id="edit-manage-settings-error" class="form-error" style="display:none; margin-top:8px;"></div>`) : ''}
                            ${isSub && profile.profileType === 'Restricted' && this.canActAsMain() ? this.renderSection('menu',
                                t('menuItems.title'), t('menuItems.subtitle'), this.renderMenuItemsSection(profile)) : ''}
                        </div>

                        <div class="profile-dialog-actions jpf-actions">
                            <div class="dialog-action-buttons">
                                <button id="edit-cancel-btn" class="profiles-btn btn-secondary">${t('common.cancel')}</button>
                                ${isSub ? `
                                    <button id="edit-delete-btn" class="profiles-btn btn-danger-quiet">${t('profileForm.deleteProfile')}</button>
                                ` : ''}
                            </div>
                            <button id="edit-submit-btn" class="profiles-btn btn-primary">${t('common.save')}</button>
                        </div>
                    </div>
                `;

                // 1.1.2: which items need changes allowed.
                if (content.querySelector('#edit-menu-items')) {
                    this.fillMenuItemNotes(content, masterState.token);
                    this.bindMenuItemForget(content, masterState.token);
                }

                // 1.1.1: "Change <name>'s settings" for a Restricted profile.
                const manageBtn = content.querySelector('#edit-manage-settings-btn');
                if (manageBtn) {
                    manageBtn.addEventListener('click', () => {
                        const errEl = content.querySelector('#edit-manage-settings-error');
                        if (errEl) errEl.style.display = 'none';
                        this.startManagedSettings(profile, (text) => {
                            if (!errEl) return;
                            errEl.innerHTML = text;
                            errEl.style.display = 'block';
                        });
                    });
                }

                // Remove now lives inside the picker, next to Change picture, and shows
                // itself from setPreview — so there is nothing left to wire here.
                const avatarPicker = this.initAvatarPicker(
                    content, 'edit', avatarLibrary, profile.profileImage,
                    (src) => {
                        // Colour dimming is the picker's own business now; this callback
                        // is only here to put the initial back when the picture goes.
                        const preview = document.getElementById('edit-image-upload-preview');
                        if (preview && !src) preview.innerHTML = escapeHtml(profile.avatarInitial);
                    },
                    { enabled: !!profile.transparentAvatar, color: profile.avatarColor });

                // Select all libraries logic for edit
                const selectAllCheckbox = document.getElementById('edit-select-all-libraries');
                const libCheckboxes = content.querySelectorAll('.library-checkbox');
                if (selectAllCheckbox) {
                    const allChecked = libCheckboxes.length > 0 && Array.from(libCheckboxes).every(c => c.checked);
                    selectAllCheckbox.checked = allChecked;

                    selectAllCheckbox.addEventListener('change', (e) => {
                        const isChecked = e.target.checked;
                        libCheckboxes.forEach(cb => {
                            cb.checked = isChecked;
                        });
                    });

                    libCheckboxes.forEach(cb => {
                        cb.addEventListener('change', () => {
                            const allChecked = Array.from(libCheckboxes).every(c => c.checked);
                            selectAllCheckbox.checked = allChecked;
                        });
                    });
                }

                // Clear PIN logic
                let isPinCleared = false;
                const clearPinBtn = document.getElementById('edit-clear-pin-btn');
                if (clearPinBtn) {
                    clearPinBtn.addEventListener('click', (e) => {
                        e.preventDefault();
                        isPinCleared = true;
                        document.getElementById('edit-pin-input').value = '';
                        document.getElementById('edit-pin-input').placeholder = t('profileForm.pinPlaceholderUnprotected');
                        clearPinBtn.style.display = 'none';
                    });
                }


                // Save handler
                document.getElementById('edit-submit-btn').addEventListener('click', () => {
                    // 1.1.2.5: back from "Change <name>'s settings", the household PIN once.
                    if (this._pinOnSave && !this.masterPin) {
                        this._askHouseholdPin(() => document.getElementById('edit-submit-btn').click());
                        return;
                    }
                    const name = document.getElementById('edit-name-input').value.trim();
                    const pinVal = document.getElementById('edit-pin-input').value;
                    const bypassCb = document.getElementById('edit-local-bypass-checkbox');
                    const bypassPin = bypassCb.disabled ? undefined : bypassCb.checked;
                    
                    let rating = null;
                    let checkedLibs = null;
                    // Null for the master profile, which has no tag editor — the server reads
                    // null as "leave unchanged".
                    let blockedTags = null;
                    let allowedTags = null;
                    if (!profile.isMaster) {
                        blockedTags = this.getTagEditorValues(content, 'edit-blocked-tags');
                        allowedTags = this.getTagEditorValues(content, 'edit-allowed-tags');
                        rating = document.getElementById('edit-rating-select').value;
                        const rawLibs = [];
                        content.querySelectorAll('.library-checkbox:checked').forEach(cb => {
                            // Same guard as the create form.
                            if (isGuidLike(cb.value)) rawLibs.push(cb.value);
                        });
                        // Send null (not empty array) when no libraries are checked.
                        // An empty array tells the server "allow no libraries",
                        // while null means "inherit all accessible libraries from master".
                        checkedLibs = rawLibs.length > 0 ? rawLibs : null;
                    }
                    const lockoutSel = document.getElementById('edit-lockout-select');
                    const lockoutMinutes = lockoutSel ? parseInt(lockoutSel.value, 10) : undefined;

                    // Report validation failures inline next to the offending field as well as
                    // in a dialog. A dialog alone is fragile — when it was rendering behind the
                    // overlay this button looked completely dead on an invalid PIN.
                    const pinError = document.getElementById('edit-pin-error');
                    const showPinError = (msg) => {
                        if (pinError) {
                            pinError.textContent = msg;
                            pinError.style.display = 'block';
                        }
                        const input = document.getElementById('edit-pin-input');
                        if (input) {
                            input.style.borderColor = 'var(--jpf-danger)';
                            input.focus();
                        }
                    };
                    if (pinError) pinError.style.display = 'none';
                    const pinInputEl = document.getElementById('edit-pin-input');
                    if (pinInputEl) pinInputEl.style.borderColor = '';

                    if (!name) {
                        this.showAlert(t('errors.validationError'), t('profileForm.nameRequired'));
                        return;
                    }

                    // What is typed in the box comes first. "Clear PIN" empties the field
                    // but leaves it on screen, and the clear used to be checked first: a
                    // parent who cleared and then typed a new PIN saved an unprotected
                    // profile and was told it had worked (R-1214). Clear means "no PIN"
                    // only while the box is still empty.
                    let pin = null;
                    if (pinVal) {
                        if (!/^\d+$/.test(pinVal)) {
                            showPinError(t('profileForm.pinMustBeDigits'));
                            return;
                        }
                        if (pinVal.length !== 4) {
                            showPinError(t('profileForm.pinLengthEdit', { count: pinVal.length }));
                            return;
                        }
                        pin = pinVal;
                    } else if (isPinCleared) {
                        pin = ''; // Tells backend to clear the PIN
                    }

                    const updateUrl = apiClient.getUrl('plugins/homestead/update');
                    fetch(updateUrl, {
                        method: 'POST',
                        headers: this.jsonHeaders(masterState.token),
                        body: JSON.stringify({
                            profileId: profile.profileUserId,
                            profileName: name,
                            pin: pin,
                            // 1.1.18: the stored colour until the picture changes (initAvatarPicker).
                            avatarColor: avatarPicker.get().color,
                            maxParentalRating: rating || null,
                            enabledFolders: checkedLibs,
                            blockedTags: blockedTags,
                            allowedTags: allowedTags,
                            masterPin: this.masterPin,
                            lockoutMinutes: lockoutMinutes,
                            bypassPinOnLocalNetwork: bypassPin,
                            profileImage: avatarPicker.get().image,
                            profileImageThumb: avatarPicker.get().thumb,
                            avatarLibraryId: avatarPicker.get().libraryId,
                            transparentAvatar: avatarPicker.get().transparent,
                            profileType: this.readProfileType(content, 'edit'),
                            allowedMenuItems: this.readAllowedMenuItems(content)
                        })
                    })
                    .then(res => {
                        if (!res.ok) return res.text().then(serverText).then(text => { throw new Error(text); });
                        // The main account just changed its own PIN. This is the one the server
                        // checks on every later change, so keeping the old one made each of them
                        // fail as an incorrect main PIN, and count as a wrong try, until Done.
                        if (pin !== null && this.normalizeGuid(profile.profileUserId) === this.normalizeGuid(masterState.masterUserId)) {
                            this.masterPin = pin || null;
                        }
                        this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token, /* forceRefresh */ true);
                    })
                    .catch(err => this.showAlert(t('errors.error'), t('errors.savingProfile', { message: escapeHtml(this._pinWording(err.message)) })));
                });

                // Delete handler
                const delBtn = document.getElementById('edit-delete-btn');
                if (delBtn) {
                    delBtn.addEventListener('click', () => {
                        this.showConfirmDialog(t('profileForm.deleteProfile'), t('profileForm.deleteConfirmMessage', { name: escapeHtml(profile.profileName) }), () => {
                            this.executeProfileDeletion(profile.profileUserId);
                        });
                    });
                }
// Cancel handler
                document.getElementById('edit-cancel-btn').addEventListener('click', () => {
                    this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token);
                });
                this.bindProfileTypePicker(content, 'edit');
                this.initTVCheckboxes(content);
                this.initTagEditors(content);
            })
            .catch(err => {
                this.showAlert(t('errors.error'), t('errors.loadProfileDetails', { message: escapeHtml(this._pinWording(err.message)) }));
                this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token);
            });
        },

        // Homestead: showHomesteadModal, loadHomesteadStatus and
        // renderHomesteadStatus (the "Your Homestead" screens for linking households) are removed.
        // Links are off, and nothing opened them any more.

        /// Lets the account holder choose between the forced gate and native-menu access.
        /// A per-account preference rather than a server setting — some households want the
        /// Netflix-style "Who's Watching?" screen, others find it intrusive, and neither
        /// answer should be imposed on the other by whoever runs the server.
        /// Everything that is not a profile.
        ///
        /// Homestead has three scopes of setting in this build: per profile (Edit Profile),
        /// per account (Switcher Style) and server-wide (the dashboard).
        showSettingsMenu: function () {
            this.beginNavigation();

            const content = document.querySelector('.profiles-modal-content');
            if (!content) return;

            const entry = (id, icon, title, body) => `
                <div class="settings-menu-entry jpf-choice focusable" id="${id}" tabindex="0" role="button">
                    <span class="material-icons jpf-choice-icon">${icon}</span>
                    <div style="flex: 1 1 auto; min-width: 0;">
                        <div style="font-weight: 700; font-size: 1rem; margin-bottom: 4px;">${title}</div>
                        <div style="font-size: 0.85rem; color: var(--jpf-text-2); line-height: 1.5;">${body}</div>
                    </div>
                </div>
            `;

            content.innerHTML = `
                <h1 class="profiles-title">${t('settings.title')}</h1>
                <div class="create-profile-container" style="max-width: var(--jpf-w-form); width: 100%;">
                    <div style="display: flex; flex-direction: column; gap: var(--jpf-gap); width: 100%;">
                        ${entry('settings-switcher-style', 'switch_account', t('settings.switcherStyleTitle'),
                            t('settings.switcherStyleBody'))}
                        ${''/* Homestead: no "Your Homestead" entry. Households can't be linked. */}
                    </div>
                    <div class="homestead-dialog-actions jpf-actions" style="margin-top: 2rem !important; display: flex !important; justify-content: flex-start !important; width: 100% !important;">
                        <button id="settings-back-btn" class="profiles-btn btn-secondary" style="padding: 10px 24px !important; font-size: 1rem !important; margin: 0 !important; width: auto !important;">${t('common.back')}</button>
                    </div>
                </div>
            `;

            const open = (id, fn) => {
                const el = content.querySelector('#' + id);
                if (!el) return;
                el.addEventListener('click', () => fn.call(this));
                el.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); el.click(); }
                });
            };
            open('settings-switcher-style', this.showSwitcherModeModal);

            const back = content.querySelector('#settings-back-btn');
            if (back) {
                back.addEventListener('click', () => {
                    const st = this.readMasterState();
                    if (st) {
                        this.fetchAndRenderProfiles(ApiClient, st.masterUserId, st.token, /* forceRefresh */ true);
                    }
                });
            }

        },

        showSwitcherModeModal: function () {
            this.beginNavigation();
            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState) return;

            const content = document.querySelector('.profiles-modal-content');
            if (!content) return;

            const prefs = this.getSwitcherPrefs() || { askOnStartup: true, location: 'menu' };

            // What the startup box shows is this device's answer when it keeps its own, and
            // the household's otherwise — the same thing shouldAskOnStartup acts on, so the
            // box can never disagree with what the device will actually do.
            const synced = this.isGateSynced();
            const ownAsk = this.getDeviceGatePref();
            const askOnStartup = ownAsk !== null ? ownAsk : prefs.askOnStartup;

            content.innerHTML = `
                <h1 class="profiles-title">${t('switcher.title')}</h1>
                <div class="create-profile-container" style="max-width: 560px; width: 100%;">
                    <p style="color: var(--jpf-text-2); font-size: 0.9rem; line-height: 1.5; margin: 0 0 1.5rem 0; text-align: left;">
                        ${t('switcher.intro')}
                    </p>

                    <div class="homestead-form-group" style="gap: 4px; text-align: left; margin-bottom: 1.5rem;">
                        <label class="library-check-label" style="display: inline-flex !important; align-items: center !important; gap: 0.5rem !important; cursor: pointer !important; user-select: none !important; font-size: 0.95rem !important; font-weight: 600 !important; position: relative !important;">
                            <input type="checkbox" id="switcher-ask-startup" ${askOnStartup ? 'checked' : ''} style="cursor: pointer !important; accent-color: var(--jpf-accent) !important; position: relative !important; opacity: 1 !important; width: 18px !important; height: 18px !important; margin: 0 !important; padding: 0 !important; flex-shrink: 0 !important;" />
                            <span>${t('switcher.askOnStartup')}</span>
                        </label>
                        <div class="form-hint" style="margin-left: 1.6rem !important; font-size: 0.78rem !important; position: relative !important; display: block !important;">
                            ${t('switcher.askOnStartupHint')}
                        </div>

                        <!-- Indented under the box it governs: it qualifies the startup question. -->
                        <label class="library-check-label" style="display: inline-flex !important; align-items: center !important; gap: 0.5rem !important; cursor: pointer !important; user-select: none !important; font-size: 0.88rem !important; font-weight: 600 !important; position: relative !important; margin-left: 1.6rem !important; margin-top: 10px !important;">
                            <input type="checkbox" id="switcher-sync-devices" ${synced ? 'checked' : ''} style="cursor: pointer !important; accent-color: var(--jpf-accent) !important; position: relative !important; opacity: 1 !important; width: 16px !important; height: 16px !important; margin: 0 !important; padding: 0 !important; flex-shrink: 0 !important;" />
                            <span>${t('switcher.syncAskAcrossDevices')}</span>
                        </label>
                        <div class="form-hint" style="margin-left: 3.1rem !important; font-size: 0.78rem !important; position: relative !important; display: block !important;">
                            ${t('switcher.syncAskAcrossDevicesHint')}
                        </div>
                    </div>

                    <div id="switcher-mode-error" style="display: none; color: var(--jpf-danger); font-size: 0.85rem; font-weight: 600; margin-top: 12px;"></div>
                    <div class="homestead-dialog-actions jpf-actions" style="margin-top: 2rem !important; display: flex !important; justify-content: flex-start !important; width: 100% !important;">
                        <button id="switcher-mode-back-btn" class="profiles-btn btn-secondary" style="padding: 10px 24px !important; font-size: 1rem !important; margin: 0 !important; width: auto !important;">${t('common.done')}</button>
                    </div>
                </div>
            `;

            // Back to Settings, which is where this was opened from.
            const goBack = () => this.showSettingsMenu();

            const backBtn = content.querySelector('#switcher-mode-back-btn');
            if (backBtn) backBtn.addEventListener('click', goBack);

            const errDiv = content.querySelector('#switcher-mode-error');
            const askCb = content.querySelector('#switcher-ask-startup');

            const save = (askOnStartup) => {
                errDiv.style.display = 'none';
                return fetch(apiClient.getUrl('plugins/homestead/preferences'), {
                    method: 'POST',
                    headers: this.jsonHeaders(masterState.token),
                    body: JSON.stringify({ askOnStartup: askOnStartup })
                })
                .then(res => res.ok ? res.json() : Promise.reject(new Error(t('errors.couldNotSaveThat'))))
                .then(saved => {
                    const ask = (saved.askOnStartup !== undefined ? saved.askOnStartup : saved.AskOnStartup) === true;
                    this._cacheSwitcherPrefs(ask, 'menu', masterState.masterUserId);
                    return { askOnStartup: ask, location: 'menu' };
                })
                .catch(err => {
                    errDiv.textContent = this._pinWording(err.message) || t('errors.couldNotSaveThat');
                    errDiv.style.display = 'block';
                    return null;
                });
            };

            const syncCb = content.querySelector('#switcher-sync-devices');

            /// Reverts a checkbox and says why, so a box can never sit there showing a
            /// state that was never stored — the same rule the location cards follow.
            const refuse = (cb, message) => {
                cb.checked = !cb.checked;
                errDiv.textContent = message || t('errors.couldNotSaveThat');
                errDiv.style.display = 'block';
            };

            if (askCb) {
                askCb.addEventListener('change', () => {
                    // A device keeping its own answer stores it here and nowhere else. No
                    // request, so the other devices never learn about it.
                    if (!this.isGateSynced()) {
                        errDiv.style.display = 'none';
                        if (!this.setDeviceGate(false, askCb.checked)) {
                            refuse(askCb, t('switcher.notSavedBody'));
                        }
                        return;
                    }

                    save(askCb.checked).then(applied => {
                        // Revert the box if the server refused, so it cannot sit there
                        // showing a state that was never stored.
                        if (!applied) askCb.checked = !askCb.checked;
                    });
                });
            }

            if (syncCb && askCb) {
                syncCb.addEventListener('change', () => {
                    errDiv.style.display = 'none';

                    if (!syncCb.checked) {
                        // Seed the device with the answer already on screen, so leaving the
                        // household changes nothing until the box above is actually touched.
                        if (!this.setDeviceGate(false, askCb.checked)) {
                            refuse(syncCb, t('switcher.notSavedBody'));
                        }
                        return;
                    }

                    // Rejoining pushes this device's answer up, so the household adopts
                    // what is on screen right now. Sent before the local entry is cleared:
                    // if the server refuses, the device is left exactly as it was rather
                    // than dropped back onto a household answer nobody asked for.
                    save(askCb.checked).then(applied => {
                        if (!applied) { syncCb.checked = false; return; }
                        this.setDeviceGate(true);
                    });
                });
            }

            this.initTVCheckboxes(content);

            setTimeout(() => {
                const first = content.querySelector('#switcher-ask-startup');
                if (first) first.focus();
            }, 250);
        },

        executeProfileDeletion: function (profileId) {
            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState) return;

            const url = apiClient.getUrl('plugins/homestead/delete');

            fetch(url, {
                method: 'POST',
                headers: this.jsonHeaders(masterState.token),
                body: JSON.stringify({ 
                    profileId: profileId,
                    masterPin: this.masterPin
                })
            })
            .then(res => {
                if (!res.ok) throw new Error(t('errors.failedDeleteProfile'));
                this.fetchAndRenderProfiles(apiClient, masterState.masterUserId, masterState.token, /* forceRefresh */ true);
            })
            .catch(err => this.showAlert(t('errors.error'), t('errors.deletingProfile', { message: escapeHtml(this._pinWording(err.message)) })));
        },


        /// Closes the MUI menu. Our cloned row has no React handler, so nothing would
        /// dismiss it otherwise. Escape is what MUI itself listens for; clicking the
        /// backdrop is the fallback for builds where that listener is not attached.
        closeUserMenu: function () {
            const menu = document.getElementById('app-user-menu');

            // Dispatched INSIDE the menu, not on the document.
            //
            // MUI's Modal handles Escape with an onKeyDown on its own root element, so the
            // event has to travel through that element to be seen. Dispatched on
            // `document` — which is what this did — the propagation path is [window,
            // document] and the modal is never on it, so the call has never once closed
            // anything. Only the backdrop click below has, and when that missed too the
            // menu stayed open with its focus trap live, fighting ours for focus until the
            // stack overflowed. See onFocusIn.
            //
            // Dispatched on a node inside the menu and allowed to bubble, it passes through
            // the modal root whether the id sits on that root or on the paper within it.
            const from = menu
                ? (menu.contains(document.activeElement) ? document.activeElement
                    : (menu.firstElementChild || menu))
                : null;
            if (from) {
                from.dispatchEvent(new KeyboardEvent('keydown', {
                    key: 'Escape', code: 'Escape', keyCode: 27, which: 27,
                    bubbles: true, cancelable: true
                }));
            }

            setTimeout(() => {
                const backdrop = document.querySelector('#app-user-menu .MuiBackdrop-root, .MuiModal-root .MuiBackdrop-root');
                if (backdrop) backdrop.click();
            }, 60);
        },

        // ── One profile button, one picture (1.1.1) ─────────────────────────
        // Jellyfin's own user button (top right) is the profile button. It opens Jellyfin's
        // menu page, where Homestead adds the profile's picture, its name, Choose a picture
        // and Switch profile. The Profile page shows the profile's name, and its Add Image
        // opens the same picker. Pictures are saved through me/picture; a built-in avatar is
        // also the account's Jellyfin picture (the server does that), so every app shows it.

        /// The signed-in account as its household knows it: its id, the name to show (the
        /// profile's, never the hidden account's), its picture, colour and initial, its role,
        /// and whether it has a PIN. Null outside a household. From the last list.
        _currentAccount: function () {
            let current = '';
            try { current = (typeof ApiClient !== 'undefined' && ApiClient) ? this.normalizeGuid(ApiClient.getCurrentUserId()) : ''; } catch (e) { return null; }
            if (!current) return null;
            let list = null;
            try { list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null'); } catch (e) { /* unreadable */ }
            const me = Array.isArray(list) ? list.find(p => p && this.normalizeGuid(p.profileUserId) === current) : null;
            if (!me) return null;
            // 1.1.2.1 (live, 8 Dec): an administrator outside a household is no household
            // account, whatever a list left in this browser says; and an administrator main
            // account is one only once the server has said so (preferences), so a list from
            // before can't draw a Switch profile that leads nowhere.
            if (this._isAdminOutsideHousehold()) return null;
            if (me.isMaster && me.isAdministrator && this._adminCheckedFor !== current) return null;
            const name = me.profileName || '';
            return {
                id: current,
                name: name,
                picture: me.profileImage || null,
                color: me.avatarColor || DEFAULT_AVATAR_COLOR,
                initial: me.avatarInitial || (name ? name.charAt(0).toUpperCase() : '?'),
                transparent: !!me.transparentAvatar,
                role: me.isMaster ? 'main' : (me.profileType === 'Restricted' ? 'restricted' : 'full'),
                hasPin: !!me.hasPin,
                allowedMenuItems: Array.isArray(me.allowedMenuItems) ? me.allowedMenuItems : []
            };
        },

        /// The household list, asked for once per account and page when this browser holds
        /// none with the signed-in account in it. The pages Homestead adds to are drawn from
        /// that list, and only the gate and the kept main sign-in fetched it, so a browser
        /// without them (its storage cleared, or an administrator's sign-in earlier in the
        /// same page dropping the list) drew no Homestead section on the menu page until the
        /// next sign-in (live, 8 Dec). After the preferences, which say whether this is an
        /// administrator outside a household (never listed); the list is the caller's own,
        /// as the gate asks for it.
        _ensureOwnListing: function () {
            if (this._panicLinkAvailable === null || this._isAdminOutsideHousehold() || this.managedSession()) return;
            let id = '';
            let token = null;
            try {
                id = this.normalizeGuid(ApiClient.getCurrentUserId() || '');
                token = ApiClient.accessToken();
            } catch (e) { return; }
            if (!id || !token || this._ownListingFor === id) return;
            this._ownListingFor = id;
            fetch(ApiClient.getUrl('plugins/homestead/list'), { cache: 'no-store', headers: this.getAuthHeaders(token) })
                .then(res => res.ok ? res.json() : Promise.reject(new Error('list unavailable')))
                .then(profiles => {
                    // Another account signed in while this was asked: not its list.
                    if (this._lastSignedInUser !== id || this._isAdminOutsideHousehold()) return;
                    const normalized = this.normalizeProfiles(profiles);
                    if (!normalized.some(p => p && this.normalizeGuid(p.profileUserId) === id)) return;
                    try { localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(normalized)); } catch (e) { return; }
                    this._homesteadAccountFor = null;
                    this._homesteadHash = null;
                    this._householdMarkFor = null;
                })
                .catch(() => { /* drawn without Homestead's section, as before */ });
        },

        /// True while a Restricted profile is in use, outside "Change Kids' settings".
        isRestrictedView: function () {
            return this.householdRole() === 'restricted' && !this.managedSession();
        },

        /// Once per route change, for a few ticks while React draws the page: the header
        /// button, and the menu page or Profile page Homestead adds to. Costs one string test
        /// on a tick with nothing to do (tests/js/routetick.js).
        syncHomesteadPages: function (hash) {
            const h = hash || '';
            const onMenu = h.indexOf('mypreferencesmenu') !== -1;
            // An administrator outside a household: where Switch profile would be, why not.
            if (onMenu && this._homesteadTicks > 0 && this._isAdminOutsideHousehold()) this.syncAdminNote();
            if (h !== this._homesteadHash) {
                this._homesteadHash = h;
                this._homesteadTicks = 8;
            }
            // The menu page is kept in step for as long as it is open: plugins add their
            // items to it late, and a Restricted profile must not see them.
            if (this._homesteadTicks <= 0 && !(onMenu && this._restrictedSeen)) return;
            if (this._homesteadTicks > 0) this._homesteadTicks--;
            // Read once per route change, not on every tick of the window.
            if (this._homesteadAccountFor !== h) {
                this._homesteadAccount = this._currentAccount();
                // Read again on the next tick while nobody is signed in yet: on a reload the
                // signed-in user comes late. An account outside the household is read once.
                let signedIn = false;
                try { signedIn = typeof ApiClient !== 'undefined' && !!ApiClient && !!ApiClient.getCurrentUserId(); } catch (e) { /* no client yet */ }
                if (this._homesteadAccount || signedIn) this._homesteadAccountFor = h;
            }
            const account = this._homesteadAccount;
            if (!account) this._ensureOwnListing();
            this._restrictedSeen = !!account && account.role === 'restricted' && !this.managedSession();
            // The first-use avatar step, on the home page Homestead opens a profile at, once
            // Who's Watching is gone.
            // 1.1.1.1: only once Jellyfin has drawn the page (viewshow), never during its start.
            if (account && this._firstAvatarFor !== account.id && (h === '' || h.indexOf('#/home') === 0)
                && this._viewShowFired && !document.getElementById('profiles-gate-overlay')) {
                this._firstAvatarFor = account.id;
                this.checkFirstAvatar(account);
            }
            this.syncHeaderUserButton(account);
            if (this._restrictedSeen) this.syncRestrictedExtras();
            // 1.1.2: plugin menu items, learnt by the household's other browsers and
            // shown to a Restricted profile only when allowed.
            if (account) {
                this._watchDrawer();
                this._watchHeader();
                // 1.1.5: a hidden home tab opened by its address.
                if (this._restrictedSeen && this._blockHiddenTab(account, h)) return;
                if (this._restrictedSeen) this.markAllowedPluginItems(account);
                else if (onMenu) this.discoverPluginMenuItems();
            }
            if (onMenu) this.syncMenuSection(account);
            else if (h.indexOf('userprofile') !== -1) this.syncProfilePage(account);
            else if (/mypreferences(display|home|controls|playback)/.test(h)) this.syncRestrictedSettingsPage(h, account);
        },

        /// Jellyfin's user button: the profile's name as its title, and Homestead's picture
        /// when Jellyfin has none for the account (Jellyfin paints its own when it has one).
        syncHeaderUserButton: function (account) {
            if (!account) return;
            this._bindProfileButton();
            // Jellyfin 10.11 and later draw the header with MUI: the user button is the one that
            // opens #app-user-menu, with an MuiAvatar inside it.
            const mui = document.querySelector('button[aria-controls="app-user-menu"]');
            if (mui) this._syncMuiUserButton(mui, account);
            const btn = document.querySelector('.headerUserButton');
            if (!btn) return;
            if (account.name && btn.getAttribute('title') !== account.name) {
                btn.setAttribute('title', account.name);
                btn.setAttribute('aria-label', account.name);
            }
            const jellyfinPainted = btn.classList.contains('headerUserButtonRound') && !btn.getAttribute('data-jpf-painted');
            if (jellyfinPainted || !account.picture) return;
            const src = safeImageSrc(thumbSrc(account.picture));
            if (!src || btn.getAttribute('data-jpf-painted') === src) return;
            this._paintHeaderButton(btn, src);
        },

        /// The MUI user button: the profile's name where Jellyfin puts the account's (the
        /// picture's alt text), and Homestead's picture when Jellyfin has none.
        _syncMuiUserButton: function (btn, account) {
            const avatar = btn.querySelector('.MuiAvatar-root');
            if (!avatar) return;
            const img = avatar.querySelector('img');
            if (img) {
                // Jellyfin's own picture: only its alt, an attribute, never its nodes.
                if (img.getAttribute('alt') !== account.name) img.setAttribute('alt', account.name);
                this._paintMuiAvatar(avatar, null);
                this._paintMuiInitial(avatar, null);
                return;
            }
            const src = account.picture ? safeImageSrc(thumbSrc(account.picture)) : null;
            this._paintMuiAvatar(avatar, src);
            // 1.1.3: no picture anywhere: its letter on its colour, as the menu
            // page shows it, instead of Jellyfin's generic person.
            this._paintMuiInitial(avatar, src ? null : account);
        },

        /// The letter avatar on Jellyfin's MUI avatar, by an attribute and a custom property
        /// only (styles.css draws it with ::after and hides the avatar's own children): never
        /// a node React made. Null takes it away.
        _paintMuiInitial: function (avatar, account) {
            if (!avatar) return;
            const initial = account ? String(account.initial || '').slice(0, 2) : '';
            if (!initial) {
                if (avatar.hasAttribute('data-jpf-initial')) {
                    avatar.removeAttribute('data-jpf-initial');
                    avatar.style.removeProperty('--jpf-initial-color');
                    avatar.style.removeProperty('--jpf-initial-ink');
                }
                return;
            }
            const color = safeColor(account.color);
            if (avatar.getAttribute('data-jpf-initial') === initial && avatar.style.getPropertyValue('--jpf-initial-color') === color) return;
            avatar.setAttribute('data-jpf-initial', initial);
            avatar.style.setProperty('--jpf-initial-color', color);
            // 1.1.18: dark or white, whichever reads on that colour.
            avatar.style.setProperty('--jpf-initial-ink', avatarInkFor(color));
        },

        /// Homestead's picture on MUI's Avatar, which React owns: a data attribute and a CSS
        /// custom property on the element, drawn by styles.css as its background with React's
        /// own children hidden. Nothing inside it is replaced, moved or removed: React keeps
        /// references to those nodes, and 1.1.1.0 replacing them (innerHTML) could make its
        /// next update throw, which takes the whole layout down with it (live, 7 Dec).
        /// `escapedSrc` is safeImageSrc's (HTML-escaped) or null to take the picture off.
        _paintMuiAvatar: function (avatar, escapedSrc) {
            if (!avatar) return;
            const url = escapedSrc ? String(escapedSrc).replace(/&amp;/g, '&') : '';
            if (!url || /["\\\n\r()]/.test(url)) {
                if (avatar.hasAttribute('data-jpf-picture')) {
                    avatar.removeAttribute('data-jpf-picture');
                    avatar.style.removeProperty('--jpf-picture');
                }
                return;
            }
            if (avatar.getAttribute('data-jpf-picture') === url) return;
            avatar.setAttribute('data-jpf-picture', url);
            avatar.style.setProperty('--jpf-picture', 'url("' + url + '")');
        },

        /// For a Restricted profile only, Jellyfin's user button opens Jellyfin's menu page (where
        /// Homestead's picture, name, Choose a picture and Switch profile are) rather than its
        /// dropdown (1.1.1).
        /// <para>1.1.2.1 (live, 8 Dec): only for a Restricted profile. In 12.4's modern layout
        /// Jellyfin's own CSS hides the menu page's Administration section, Quick Connect and
        /// Sign out (<c>#myPreferencesMenuPage .adminSection, .lnkQuickConnectPreferences,
        /// .userSection</c>); they are in the dropdown. Taking the button over for everyone
        /// left main accounts and Full profiles with no Sign out and administrators with no
        /// Dashboard. Everyone else gets Jellyfin's dropdown, whose Settings opens the menu
        /// page with Homestead's section.</para>
        _bindProfileButton: function () {
            if (this._profileButtonBound) return;
            this._profileButtonBound = true;
            document.addEventListener('click', (e) => {
                const target = e.target;
                const btn = target && target.closest && target.closest('button[aria-controls="app-user-menu"], .headerUserButton');
                if (!btn || !this._currentAccount() || !this.isRestrictedView()) return;
                // A Restricted profile allowed an item that a plugin puts only in the dropdown
                // gets the dropdown, cut down by styles.css to Settings and its
                // allowed items.
                if (this._hasAllowedDropdownItems()) return;
                e.preventDefault();
                e.stopPropagation();
                if (e.stopImmediatePropagation) e.stopImmediatePropagation();
                window.location.hash = '#/mypreferencesmenu';
            }, true);
        },

        /// 1.1.2.2 (owner, 8 Dec): Switch profile, one click from the profile button, at the top
        /// of Jellyfin's user dropdown, as Jellyfin Enhanced adds its own item there: an element
        /// of our own put in when the menu opens (an observer on the menu), put back if React
        /// redraws the list, and nothing of React's modified, moved or removed. It borrows the
        /// MUI items' classes (read from them, never changed), so it looks like them in any
        /// theme, and is a menuitem with tabindex -1, so MUI's arrow keys reach it.
        /// For a household main account (an administrator's once /preferences confirms it), a
        /// Full profile, and a Restricted profile that gets the dropdown; never an account
        /// outside a household, an administrator outside one, or a managed session.
        syncDropdownSwitch: function () {
            let list = null;
            try { list = document.querySelector('#app-user-menu .MuiMenu-list, #app-user-menu [role="menu"]'); } catch (e) { return; }
            if (!list) return;
            const ours = document.getElementById('jpf-dropdown-switch');
            if (!this._dropdownSwitchWanted()) {
                if (ours) ours.remove();
                return;
            }
            if (ours && ours.parentNode === list && list.firstElementChild === ours) return;
            const sample = list.querySelector('.MuiMenuItem-root:not(#jpf-dropdown-switch)');
            if (!sample) return;
            const item = ours || document.createElement('li');
            if (!ours) {
                item.id = 'jpf-dropdown-switch';
                item.setAttribute('role', 'menuitem');
                item.setAttribute('tabindex', '-1');
                const iconSample = sample.querySelector('.MuiListItemIcon-root');
                const textSample = sample.querySelector('.MuiListItemText-root');
                const typoSample = textSample && textSample.querySelector('.MuiTypography-root');
                const icon = document.createElement('div');
                icon.className = iconSample ? iconSample.className : 'MuiListItemIcon-root';
                const glyph = document.createElement('span');
                glyph.className = 'material-icons jpf-dropdown-switch-icon';
                glyph.setAttribute('aria-hidden', 'true');
                glyph.textContent = 'switch_account';
                icon.appendChild(glyph);
                const text = document.createElement('div');
                text.className = textSample ? textSample.className : 'MuiListItemText-root';
                const label = document.createElement('span');
                label.className = typoSample ? typoSample.className : 'MuiTypography-root';
                label.textContent = t('switcher.switchProfile');
                text.appendChild(label);
                item.appendChild(icon);
                item.appendChild(text);
                item.addEventListener('click', (e) => {
                    e.preventDefault();
                    e.stopPropagation();
                    this.closeUserMenu();
                    // MUI's close transition first, so the menu isn't fading out over the gate.
                    setTimeout(() => this.handleBubbleClick(), 80);
                });
                item.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); item.click(); }
                });
            }
            // The MUI item's look, kept current with whatever theme drew the list.
            item.className = String(sample.className || '').replace(/\bMui-(focusVisible|selected|disabled)\b/g, '').trim() + ' jpf-keep jpf-dropdown-switch';
            list.insertBefore(item, list.firstChild);
            this._bindDropdownFocus();
        },

        /// Who gets Switch profile in the user dropdown (see syncDropdownSwitch).
        _dropdownSwitchWanted: function () {
            if (this.managedSession() || this._isAdminOutsideHousehold()) return false;
            const account = this._currentAccount();
            if (!account) return false;
            return account.role !== 'restricted' || this._hasAllowedDropdownItems();
        },

        /// The menu opens on Switch profile (1.1.3, 8f; 1.1.5; 1.1.7). Jellyfin's AppUserMenu is
        /// keepMounted, so the list (and our item in it) exists while the menu is closed, and
        /// MUI focuses one of its own items only when the menu opens (autoFocusItem). So this acts
        /// on that focus. When focus comes into the menu (#app-user-menu) from outside it, the
        /// menu has just opened: once MUI has settled, focus on any of its items, the list or the
        /// menu's paper is moved to ours, now first. 1.1.7 Firefox landed on
        /// Profile all the same, which reads as its focus arriving in steps (the menu first, then
        /// the item, which looked like a move inside the menu); so the move waits for MUI, and for
        /// a short while after opening, while no key has been pressed, MUI putting focus back on
        /// one of its items is moved again. MUI's MenuList finds the next and previous items from
        /// document.activeElement and the list's children in order, so its arrow keys go on from
        /// ours. 1.1.7 (the reviewer's Firefox method, ElegantFin on, reads from 50 ms): the move is
        /// made at once, in the focus event itself, and again once MUI has settled; and rather
        /// than a fixed time, MUI focusing one of its items is moved for as long as the person
        /// hasn't acted in the menu: a key or a pointer press in it ends that, and from then on
        /// every move is theirs.
        _bindDropdownFocus: function () {
            if (this._dropdownFocusBound || typeof document === 'undefined' || !document.addEventListener) return;
            this._dropdownFocusBound = true;
            document.addEventListener('focusin', (e) => this._onDropdownFocus(e), true);
            const acted = (e) => {
                const menu = document.getElementById('app-user-menu');
                if (menu && e && e.target && typeof menu.contains === 'function' && menu.contains(e.target)) this._dropdownKeyed = true;
            };
            document.addEventListener('keydown', acted, true);
            document.addEventListener('pointerdown', acted, true);
            document.addEventListener('mousedown', acted, true);
        },

        _onDropdownFocus: function (e) {
            const ours = document.getElementById('jpf-dropdown-switch');
            if (!ours || !e || !e.target || e.target === ours) return false;
            const list = ours.parentNode;
            if (!list) return false;
            const menu = document.getElementById('app-user-menu') || list;
            const inMenu = n => !!n && (n === menu || n === list || (typeof menu.contains === 'function' && menu.contains(n)) || (typeof list.contains === 'function' && list.contains(n)));
            if (!inMenu(e.target)) return false;
            if (!inMenu(e.relatedTarget)) {
                // Into the menu from outside it: it has just opened.
                this._dropdownOpening = true;
                this._dropdownKeyed = false;
            } else if (!this._dropdownOpening || this._dropdownKeyed) {
                // A move inside the menu after a key or a pointer press in it: the person's.
                return false;
            }
            const move = () => {
                const active = document.activeElement;
                if (ours.parentNode === list && active && active !== ours && inMenu(active) && !this._dropdownKeyed) ours.focus();
            };
            // At once, so MUI's item never holds focus for a moment, and again after MUI has
            // finished its own focus handling for the open.
            move();
            setTimeout(move, 30);
            return true;
        },

        /// Whether the account in use may see an item in the user dropdown.
        _hasAllowedDropdownItems: function () {
            const account = this._currentAccount();
            return !!account && (account.allowedMenuItems || []).some(k => k.indexOf('dropdown:') === 0 && !this._isSeerrItem(k) && !this._isHomesteadKey(k));
        },

        _paintHeaderButton: function (btn, escapedSrc) {
            btn.setAttribute('data-jpf-painted', escapedSrc);
            btn.classList.add('headerUserButtonRound', 'jpf-header-picture');
            btn.innerHTML = '';
            // escapedSrc is HTML-escaped; the browser decodes it in the attribute below.
            const img = document.createElement('span');
            img.className = 'jpf-header-picture-img';
            img.innerHTML = `<img src="${escapedSrc}" alt="" onerror="this.remove()" />`;
            btn.appendChild(img);
        },

        // ── Extra menu items (1.1.2) ───────────────────────────────────────
        // Items other plugins add to Jellyfin's menu page and to the side menu are hidden from a
        // Restricted profile (1.1.1). Its main account chooses, in Edit Profile, which of them
        // it may see. Items are told apart by a key made from the element (its id, else its own
        // class, else its address), learnt in the main account's browser as it sees them.

        PLUGIN_ITEMS_KEY: 'jpf-plugin-menu-items',

        /// Jellyfin 12.4's own rows on the menu page (src/apps/legacy/routes/user/settings).
        JELLYFIN_MENU_ROW: /(^|\s)(lnkUserProfile|lnkQuickConnectPreferences|lnkDisplayPreferences|lnkHomePreferences|lnkPlaybackPreferences|lnkSubtitlePreferences|lnkControlsPreferences|clientSettings|downloadManager|selectServer|exitApp|btnLogout)(\s|$)/,

        /// Jellyfin 12.4's own items in the user dropdown (src/components/toolbar/AppUserMenu.tsx):
        /// links to its own pages.
        JELLYFIN_DROPDOWN_HREF: /^#\/(userprofile|mypreferencesmenu|dashboard|metadata|quickconnect|selectserver|downloads)\b/i,

        /// A plugin item's key, or null for one that can't be told apart.
        _menuItemKey: function (el, where) {
            if (!el) return null;
            if (el.id) return where + ':#' + el.id;
            const own = Array.prototype.find.call(el.classList || [], c => !/^(listItem-border|navMenuOption|lnkMediaFolder|emby-button|focusable|show-focus|jpf-.*|Mui.*|css-.*)$/.test(c));
            if (own) return where + ':.' + own;
            const href = el.getAttribute && el.getAttribute('href');
            return href && href !== '#' ? where + ':' + href : null;
        },

        /// Homestead's own elements (Switch profile in the dropdown, the menu page's section) and
        /// keys made from them are never another plugin's item: never learnt, offered or hidden
        /// (1.1.2.4: the dropdown's Switch profile was learnt as "dropdown:#jpf-dropdown-switch",
        /// offered in Extra menu items, and for a Restricted profile lost its jpf-keep).
        _isHomesteadElement: function (el) {
            return !!el && /(^|\s)(jpf-|profiles-)/.test(String(el.className || '') + ' ' + String(el.id || ''));
        },
        _isHomesteadKey: function (key) {
            return /^[a-z]+:[#.](jpf-|profiles-)/i.test(key || '') || this._isJellyfinKey(key);
        },

        /// A key 1.1.5 learnt from one of Jellyfin's own links (its home, "#/"): never offered.
        _isJellyfinKey: function (key) {
            return /^(header|drawer):#!?\/$/i.test(key || '');
        },

        /// The home tab an address opens (#/home?tab=N), or null for any other address.
        _homeTabOf: function (href) {
            const m = /^#!?\/home(?:\.html)?\?(?:[^#]*&)?tab=(\d+)/.exec(String(href || ''));
            return m ? parseInt(m[1], 10) : null;
        },

        /// Jellyfin 12.4's own links in its header and side menu (1.1.5): home and its two tabs,
        /// a library view (it carries the library's id), the core pages, and the menu links an
        /// administrator sets in Jellyfin (external, opened in a new tab). Anything else there is
        /// another plugin's.
        _isJellyfinNavLink: function (a) {
            const href = String((a && a.getAttribute && a.getAttribute('href')) || '');
            const target = a && a.getAttribute ? (a.getAttribute('target') || '') : '';
            if (target === '_blank' && /^https?:\/\//i.test(href)) return true;
            // 1.1.7 the header's logo and server name, Jellyfin's home as "#/".
            if (/^#!?\/$/.test(href)) return true;
            if (/^#!?\/home(?:\.html)?(?:\?|$)/.test(href)) { const tab = this._homeTabOf(href); return tab === null || tab < 2; }
            if (/[?&](topParentId|parentId)=/.test(href)) return true;
            return /^#!?\/(movies|tv|music|livetv|homevideos|books|list|collections|playlists|dashboard|metadata|mypreferencesmenu|userprofile|search|queue|quickconnect|selectserver|downloads)(?:[.?/]|$)/i.test(href);
        },

        /// A home tab this Restricted profile may not see, opened by its address: back to home.
        _blockHiddenTab: function (account, hash) {
            const tab = this._homeTabOf(hash);
            if (tab === null || tab < 2) return false;
            if ((account.allowedMenuItems || []).indexOf('tab:' + tab) !== -1) return false;
            try { window.location.replace(String(window.location.href).replace(/#.*$/, '#/home')); } catch (e) { return false; }
            return true;
        },

        /// The header is React's and is drawn again freely; plugins add to it after. It is watched
        /// (its own subtree) so a Restricted profile never keeps another plugin's item.
        _watchHeader: function () {
            if (typeof MutationObserver === 'undefined') return;
            const header = document.querySelector('header.MuiAppBar-root');
            if (!header || this._headerWatched === header) return;
            this._headerWatched = header;
            if (this._headerInner) this._headerInner.disconnect();
            this._headerInner = new MutationObserver(() => {
                clearTimeout(this._headerPassT);
                this._headerPassT = setTimeout(() => {
                    try {
                        const account = this._currentAccount();
                        if (!account) return;
                        if (account.role === 'restricted' && !this.managedSession()) this.markAllowedPluginItems(account);
                        else this.discoverPluginMenuItems();
                    } catch (e) { /* Homestead's alone */ }
                }, 60);
            });
            this._headerInner.observe(header, { childList: true, subtree: true });
        },

        /// The plugin rows on the page now: [{ el, key, name, plugin, where }].
        _pluginMenuElements: function () {
            const out = [];
            const name = el => {
                const label = el.querySelector('.listItemBodyText, .navMenuOptionText, .sectionName');
                return ((label ? label.textContent : el.textContent) || '').trim().slice(0, 80);
            };
            const plugin = key => /jellyfinEnhanced|je-nav-|jellyseerr/i.test(key) ? 'Jellyfin Enhanced' : '';
            Array.prototype.forEach.call(document.querySelectorAll('#myPreferencesMenuPage .listItem-border'), el => {
                if (this.JELLYFIN_MENU_ROW.test(el.className || '') || /jpf-|profiles-/.test((el.className || '') + ' ' + (el.id || ''))) return;
                const href = el.getAttribute('href') || '';
                if (href === '#/dashboard' || href === '#/metadata') return;
                const key = this._menuItemKey(el, 'menu');
                if (key) out.push({ el, key, name: name(el), plugin: plugin(key), where: 'menu' });
            });
            Array.prototype.forEach.call(document.querySelectorAll('.MuiDrawer-root .navMenuOption'), el => {
                if (this._isHomesteadElement(el)) return;
                const key = this._menuItemKey(el, 'drawer');
                if (key) out.push({ el, key, name: name(el), plugin: plugin(key), where: 'drawer' });
            });
            // 1.1.5 the header's links, the side menu's list and the home tabs.
            // Custom Tabs clones Jellyfin's own #/home?tab=1 link into the header and the side
            // menu (not as .navMenuOption) and adds a home tab; anything else a plugin puts there
            // is found the same way. A home tab beyond Jellyfin's own two (Home 0, Favorites 1:
            // src/apps/modern/routes/home.tsx) is keyed by its number wherever it appears, so one
            // choice covers it in every place.
            const navName = el => {
                let label = (el && el.textContent) || '';
                Array.prototype.forEach.call((el && el.querySelectorAll) ? el.querySelectorAll('.material-icons, .MuiButton-startIcon, .MuiButton-endIcon, .MuiListItemIcon-root, svg') : [], icon => { label = label.replace(icon.textContent || '', ''); });
                return label.trim().slice(0, 80);
            };
            const addNav = (el, where, link) => {
                const a = link || el;
                if (!a || this._isHomesteadElement(el) || this._isHomesteadElement(a)) return;
                const href = (a.getAttribute && a.getAttribute('href')) || '';
                const tab = this._homeTabOf(href);
                // 1.1.7 the link inside a side-menu row is kept with its row: a home
                // tab's link is hidden by its address (styles.css) unless it has jpf-keep itself.
                const inner = a !== el ? a : null;
                if (tab !== null) {
                    if (tab >= 2) out.push({ el, link: inner, key: 'tab:' + tab, name: navName(a), plugin: '', where: 'tab', nav: true });
                    return;
                }
                if (this._isJellyfinNavLink(a)) return;
                const key = this._menuItemKey(a, where);
                if (key) out.push({ el, link: inner, key, name: navName(a), plugin: plugin(key), where, nav: true });
            };
            const bar = document.querySelector('header.MuiAppBar-root .MuiToolbar-root .MuiStack-root');
            Array.prototype.forEach.call((bar && bar.children) || [], el => {
                const tag = String(el.tagName || '').toUpperCase();
                if (tag === 'A') addNav(el, 'header');
                // Jellyfin's own button there is "More", which opens its library menu.
                else if (tag === 'BUTTON' && !el.getAttribute('aria-haspopup')) addNav(el, 'header');
            });
            const drawerList = document.querySelector('.MuiDrawer-paper ul.MuiList-root');
            Array.prototype.forEach.call((drawerList && drawerList.children) || [], li => {
                const link = li.querySelector ? li.querySelector('a') : null;
                // Headings and dividers have no link; Jellyfin Enhanced's rows are found above.
                if (!link || (li.classList && li.classList.contains('navMenuOption')) || (link.classList && link.classList.contains('navMenuOption'))) return;
                addNav(li, 'drawer', link);
            });
            if (this.isHomeRoute()) {
                Array.prototype.forEach.call(document.querySelectorAll('.emby-tabs-slider .emby-tab-button'), btn => {
                    const n = parseInt(btn.getAttribute('data-index') || '', 10);
                    if (!isNaN(n) && n >= 2 && !this._isHomesteadElement(btn)) out.push({ el: btn, key: 'tab:' + n, name: navName(btn), plugin: '', where: 'tab', nav: true });
                });
            }
            // 1.1.2.1: the user button's dropdown (MUI, 12.4's modern layout). Jellyfin's own
            // items are links to its own pages, or Sign out and Select server, which have
            // neither an id nor an address and so no key; a plugin's (Jellyfin Enhanced's
            // #jellyfinEnhancedUserMenuLink) is keyed by its id.
            Array.prototype.forEach.call(document.querySelectorAll('#app-user-menu .MuiMenuItem-root'), el => {
                if (this._isHomesteadElement(el)) return;
                const href = el.getAttribute('href') || '';
                if (this.JELLYFIN_DROPDOWN_HREF.test(href)) return;
                const key = this._menuItemKey(el, 'dropdown');
                if (!key) return;
                let label = el.textContent || '';
                Array.prototype.forEach.call(el.querySelectorAll('.material-icons, .MuiListItemIcon-root'), icon => { label = label.replace(icon.textContent || '', ''); });
                out.push({ el, key, name: label.trim().slice(0, 80), plugin: plugin(key), where: 'dropdown' });
            });
            return out;
        },

        /// Seerr's own entries stay hidden from a Restricted profile whatever is chosen.
        _isSeerrItem: function (key) {
            return /recommendations|jellyseerr/i.test(key || '');
        },

        /// The items this browser has seen, for Edit Profile: { key: { name, plugin, where, seen } }.
        /// One learnt before 1.1.2.4 (Switch profile, "dropdown:#jpf-dropdown-switch") is dropped;
        /// 1.1.7: so is one not seen in the last 30 days (1.1.9: one stored before 1.1.7 counts
        /// as seen when first read).
        readPluginMenuItems: function () {
            const all = this._readAllPluginMenuItems();
            const since = Date.now() - this.MENU_ITEMS_LISTED_MS;
            const out = {};
            Object.keys(all).forEach(k => { if ((all[k].seen || 0) >= since) out[k] = all[k]; });
            return out;
        },

        /// Remembers the plugin rows on the page (a household account that isn't Restricted).
        discoverPluginMenuItems: function () {
            const found = this._pluginMenuElements().filter(i => !this._isSeerrItem(i.key) && i.name);
            if (!found.length) return;
            this._reportMenuItems(found);
            const known = this._readAllPluginMenuItems();
            const now = Date.now();
            let changed = false;
            found.forEach(i => {
                const was = known[i.key];
                // 1.1.7: when it was seen, refreshed at most hourly.
                if (!was || was.name !== i.name || was.plugin !== i.plugin || !(now - (was.seen || 0) < 3600000)) {
                    known[i.key] = { name: i.name, plugin: i.plugin, where: i.where, seen: now };
                    changed = true;
                }
            });
            if (changed) this._writePluginMenuItems(known);
        },

        /// 1.1.7 Edit Profile lists only items seen in the last 30 days.
        MENU_ITEMS_LISTED_MS: 30 * 24 * 3600000,

        /// This browser's whole list, stale items included: { key: { name, plugin, where, seen } }.
        /// 1.1.9: one stored before 1.1.7 has no time; it gets this moment and is kept (as the
        /// server does), not taken for one never seen.
        _readAllPluginMenuItems: function () {
            try {
                const all = JSON.parse(localStorage.getItem(this.PLUGIN_ITEMS_KEY) || '{}');
                if (!all || typeof all !== 'object') return {};
                const out = {};
                let stamped = false;
                const now = Date.now();
                Object.keys(all).forEach(k => {
                    if (this._isHomesteadKey(k) || !all[k] || typeof all[k] !== 'object') return;
                    out[k] = all[k];
                    if (!out[k].seen) { out[k].seen = now; stamped = true; }
                });
                if (stamped) this._writePluginMenuItems(out);
                return out;
            } catch (e) { return {}; }
        },

        /// Stores this browser's list: at most 60, the newest kept.
        _writePluginMenuItems: function (known) {
            const kept = {};
            Object.keys(known).slice(-60).forEach(k => { kept[k] = known[k]; });
            try { localStorage.setItem(this.PLUGIN_ITEMS_KEY, JSON.stringify(kept)); } catch (e) { /* storage blocked */ }
        },

        /// Tells the server what this browser sees (1.1.3), so Edit Profile lists the
        /// household's items on any device. Only what this page hasn't reported yet, and only from
        /// an account that may choose them (the server checks: the main account or a Full profile).
        /// 1.1.9: an item already told is told again after this long (the server keeps LastSeen
        /// to within 12 hours and lists 30 days), not on every page load.
        MENU_REPORT_EVERY_MS: 6 * 3600000,
        /// 1.1.9: after a 429, this account's browser stops reporting for at least this long.
        MENU_REPORT_BACKOFF_MS: 10 * 60000,
        MENU_REPORTED_KEY: 'jpf-menu-reported',
        MENU_REPORT_WAIT_KEY: 'jpf-menu-report-wait',

        /// A small per-account map in localStorage ({ account: value }), at most 5 accounts.
        _readPerAccount: function (storageKey, account) {
            try {
                const all = JSON.parse(localStorage.getItem(storageKey) || '{}');
                return (all && typeof all === 'object' && all[account]) || null;
            } catch (e) { return null; }
        },
        _writePerAccount: function (storageKey, account, value) {
            try {
                let all = JSON.parse(localStorage.getItem(storageKey) || '{}');
                if (!all || typeof all !== 'object') all = {};
                delete all[account];
                if (value !== null && value !== undefined) all[account] = value;
                const keys = Object.keys(all).slice(-5);
                const kept = {};
                keys.forEach(k => { kept[k] = all[k]; });
                localStorage.setItem(storageKey, JSON.stringify(kept));
            } catch (e) { /* storage blocked */ }
        },

        _reportMenuItems: function (found) {
            // 1.1.5 not from a managed session ("Change <name>'s settings"): it is
            // the Restricted profile's token, which may not report (403).
            if (this.managedSession()) return;
            let token = null;
            let account = null;
            try { token = ApiClient.accessToken(); account = this.normalizeGuid(ApiClient.getCurrentUserId()); } catch (e) { return; }
            if (!token || !account) return;
            const now = Date.now();
            // 1.1.9 after a 429 this account's browser waits, quietly.
            const waitUntil = Number(this._readPerAccount(this.MENU_REPORT_WAIT_KEY, account)) || 0;
            if (waitUntil > now) return;
            if (waitUntil) this._writePerAccount(this.MENU_REPORT_WAIT_KEY, account, null);
            // 1.1.9: what this browser told the server for this account, kept across page loads:
            // only a new or changed item, or one last told 6 hours ago, is told again.
            const sent = this._readPerAccount(this.MENU_REPORTED_KEY, account) || {};
            const sig = i => i.name + '|' + (i.plugin || '') + '|' + i.where;
            const fresh = found.filter(i => { const was = sent[i.key]; return !was || was.sig !== sig(i) || !(now - (was.at || 0) < this.MENU_REPORT_EVERY_MS); }).slice(0, 60);
            if (!fresh.length) return;
            fresh.forEach(i => { sent[i.key] = { sig: sig(i), at: now }; });
            const keep = {};
            Object.keys(sent).slice(-60).forEach(k => { keep[k] = sent[k]; });
            this._writePerAccount(this.MENU_REPORTED_KEY, account, keep);
            const unsent = () => {
                const again = this._readPerAccount(this.MENU_REPORTED_KEY, account) || {};
                fresh.forEach(i => { if (again[i.key] && again[i.key].at === now) delete again[i.key]; });
                this._writePerAccount(this.MENU_REPORTED_KEY, account, again);
            };
            fetch(ApiClient.getUrl('plugins/homestead/household/menu-items'), {
                method: 'POST',
                headers: this.jsonHeaders(token),
                body: JSON.stringify({ Items: fresh.map(i => ({ Key: i.key, Name: i.name, Plugin: i.plugin || '', Where: i.where })) })
            }).then(res => {
                if (res.ok) return;
                // Not told: told again later. A 429 also stops this account's reports for at
                // least 10 minutes (longer if the server's Retry-After says so).
                unsent();
                if (res.status === 429) {
                    const after = parseInt((res.headers && res.headers.get && res.headers.get('Retry-After')) || '', 10);
                    const wait = Math.max(this.MENU_REPORT_BACKOFF_MS, isNaN(after) ? 0 : after * 1000);
                    this._writePerAccount(this.MENU_REPORT_WAIT_KEY, account, Date.now() + wait);
                }
            }).catch(() => { unsent(); /* told again on the next pass */ });
        },

        /// Adds the household's items from the server to this browser's list (1.1.3), Homestead's
        /// own and Seerr's left out. 1.1.7: the server's list is the household's (the last 30
        /// days, less what was forgotten), so an item of this browser's that isn't on it goes,
        /// unless this browser saw it in the last 10 minutes (its report may not have landed).
        mergeHouseholdMenuItems: function (items) {
            if (!Array.isArray(items)) return;
            const known = this._readAllPluginMenuItems();
            const now = Date.now();
            const onServer = {};
            let changed = false;
            items.forEach(i => {
                const key = i && (i.Key || i.key);
                const name = i && (i.Name || i.name);
                if (!key || !name || this._isHomesteadKey(key) || this._isSeerrItem(key)) return;
                onServer[key] = true;
                const seen = Date.parse(i.LastSeen || i.lastSeen || '') || now;
                const was = known[key];
                if (was && was.name && (was.seen || 0) >= seen) return;
                known[key] = was && was.name
                    ? Object.assign({}, was, { seen: seen })
                    : { name: String(name).slice(0, 80), plugin: String(i.Plugin || i.plugin || '').slice(0, 60), where: i.Where || i.where || '', seen: seen };
                changed = true;
            });
            Object.keys(known).forEach(k => {
                if (onServer[k] || now - (known[k].seen || 0) < 600000) return;
                delete known[k];
                changed = true;
            });
            if (changed) this._writePluginMenuItems(known);
        },

        /// 1.1.7 takes an item off the household's list (the server's and this
        /// browser's). A profile that has it allowed keeps it allowed.
        forgetMenuItem: function (key, token) {
            return fetch(ApiClient.getUrl('plugins/homestead/household/menu-items/forget'), {
                method: 'POST',
                headers: this.jsonHeaders(token),
                body: JSON.stringify({ Key: key })
            }).then(res => {
                if (!res.ok) throw new Error(String(res.status));
                const known = this._readAllPluginMenuItems();
                if (known[key]) { delete known[key]; this._writePluginMenuItems(known); }
                // 1.1.9: told again on the next pass if this browser still sees it.
                let account = null;
                try { account = this.normalizeGuid(ApiClient.getCurrentUserId()); } catch (e) { /* none */ }
                const sent = account && this._readPerAccount(this.MENU_REPORTED_KEY, account);
                if (sent && sent[key]) { delete sent[key]; this._writePerAccount(this.MENU_REPORTED_KEY, account, sent); }
            });
        },

        /// Edit Profile's Forget buttons: the row goes; if it was allowed, it stays allowed.
        bindMenuItemForget: function (container, token) {
            const box = container.querySelector('#edit-menu-items');
            if (!box) return;
            Array.prototype.forEach.call(box.querySelectorAll('.jpf-menu-item-forget'), btn => {
                btn.addEventListener('click', (e) => {
                    e.preventDefault();
                    e.stopPropagation();
                    const row = btn.closest('.jpf-menu-item');
                    const key = btn.getAttribute('data-key');
                    if (!row || !key || btn.disabled) return;
                    btn.disabled = true;
                    const err = row.querySelector('.jpf-menu-item-forget-error');
                    if (err) err.style.display = 'none';
                    this.forgetMenuItem(key, token).then(() => {
                        const toggle = row.querySelector('.jpf-menu-item-toggle');
                        if (toggle && toggle.checked) {
                            const kept = this._keptMenuItems(box);
                            if (kept.indexOf(key) === -1) kept.push(key);
                            box.setAttribute('data-kept', JSON.stringify(kept));
                        }
                        row.remove();
                        if (!box.querySelector('.jpf-menu-item')) {
                            const none = document.createElement('p');
                            none.className = 'form-hint';
                            none.textContent = t('menuItems.none');
                            box.appendChild(none);
                        }
                    }).catch(() => {
                        btn.disabled = false;
                        if (err) err.style.display = 'block';
                    });
                });
            });
        },

        /// The allowed keys Edit Profile doesn't list (1.1.7): kept as they are on Save.
        _keptMenuItems: function (box) {
            try {
                const kept = JSON.parse(box.getAttribute('data-kept') || '[]');
                return Array.isArray(kept) ? kept.filter(k => typeof k === 'string') : [];
            } catch (e) { return []; }
        },

        /// For a Restricted profile: the plugin rows it may see get jpf-keep (styles.css hides the
        /// rest), and Jellyfin Enhanced's drawer section is shown when one of its rows is kept.
        /// Only classes, on elements other code draws; nothing is moved or removed.
        markAllowedPluginItems: function (account) {
            const allowed = (account && account.allowedMenuItems) || [];
            this._pluginMenuElements().forEach(i => {
                const keep = allowed.indexOf(i.key) !== -1 && !this._isSeerrItem(i.key);
                // 1.1.5: a header, side-menu or home-tab item of another plugin's is hidden by the
                // class (styles.css), unless allowed. Only on elements other code made.
                if (i.nav) i.el.classList.add('jpf-plugin-item');
                i.el.classList.toggle('jpf-keep', keep);
                // 1.1.7: and the link inside a side-menu row (Custom Tabs' customTabDrawerButton_N).
                if (i.link) i.link.classList.toggle('jpf-keep', keep);
                if (keep) {
                    i.el.classList.remove('jpf-restricted-hidden');
                    const section = i.el.closest('.jellyfinEnhancedSection');
                    if (section) section.classList.add('jpf-has-allowed');
                }
            });
        },

        /// The side menu opens without a route change: when MUI adds it to the page, the same
        /// pass runs. One observer on body's own children, never the whole tree.
        _watchDrawer: function () {
            if (this._drawerWatch || typeof MutationObserver === 'undefined' || !document.body) return;
            const pass = () => {
                try {
                    const account = this._currentAccount();
                    if (!account) return;
                    if (account.role === 'restricted' && !this.managedSession()) this.markAllowedPluginItems(account);
                    else this.discoverPluginMenuItems();
                } catch (e) { /* Homestead's alone */ }
            };
            // Plugins add their rows after MUI draws the menu, so the drawer itself is watched
            // too (its own subtree, small), once per drawer element, and a pass runs after them.
            const later = () => {
                clearTimeout(this._drawerPassT);
                this._drawerPassT = setTimeout(pass, 60);
            };
            const onBody = () => {
                // The user dropdown is a portal on body too (1.1.2.1): a pass when it opens,
                // and (1.1.2.2) Switch profile at its top, kept there while React redraws it.
                const userMenu = document.querySelector('#app-user-menu');
                if (userMenu) {
                    later();
                    this.syncDropdownSwitch();
                    if (this._userMenuWatched !== userMenu) {
                        this._userMenuWatched = userMenu;
                        if (this._userMenuInner) this._userMenuInner.disconnect();
                        this._userMenuInner = new MutationObserver(() => this.syncDropdownSwitch());
                        this._userMenuInner.observe(userMenu, { childList: true, subtree: true });
                    }
                }
                const drawer = document.querySelector('.MuiDrawer-root');
                if (!drawer) return;
                if (this._drawerWatched !== drawer) {
                    this._drawerWatched = drawer;
                    if (this._drawerInner) this._drawerInner.disconnect();
                    this._drawerInner = new MutationObserver(later);
                    this._drawerInner.observe(drawer, { childList: true, subtree: true });
                }
                later();
            };
            this._drawerWatch = new MutationObserver(onBody);
            this._drawerWatch.observe(document.body, { childList: true });
            onBody();
        },

        /// Edit Profile's "Extra menu items" for a Restricted profile. 1.1.10:
        /// each row shows the item's key too, under its plugin, since names are what the
        /// household's browsers reported. 1.1.7 only
        /// items seen in the last 30 days, each with Forget; an allowed one that isn't listed
        /// isn't shown and stays allowed (data-kept), harmless if its plugin comes back.
        renderMenuItemsSection: function (profile) {
            const known = this.readPluginMenuItems();
            const allowed = profile.allowedMenuItems || [];
            const keys = Object.keys(known).filter(k => !this._isSeerrItem(k));
            const kept = allowed.filter(k => keys.indexOf(k) === -1 && !this._isSeerrItem(k) && !this._isHomesteadKey(k));
            const rows = keys.map(k => {
                const item = known[k];
                const where = item.where === 'drawer' ? t('menuItems.whereDrawer')
                    : item.where === 'dropdown' ? t('menuItems.whereDropdown')
                    : item.where === 'tab' ? t('menuItems.whereTab')
                    : item.where === 'header' ? t('menuItems.whereHeader') : t('menuItems.whereMenu');
                const plugin = item.plugin ? escapeHtml(item.plugin) + ' · ' : '';
                return `
                    <div class="jpf-menu-item">
                        <label class="jpf-menu-item-row checkbox-label">
                            <input type="checkbox" class="jpf-menu-item-toggle" data-key="${escapeHtml(k)}" ${allowed.indexOf(k) !== -1 ? 'checked' : ''} />
                            <span>
                                <span class="jpf-menu-item-name">${escapeHtml(item.name || k)}</span>
                                <span class="form-hint jpf-menu-item-where">${plugin}${where}</span>
                                <span class="form-hint jpf-menu-item-key" dir="ltr">${escapeHtml(k)}</span>
                                ${item.plugin ? `<span class="form-hint jpf-menu-item-note" data-plugin="${escapeHtml(item.plugin)}" style="display:none;"></span>` : ''}
                            </span>
                        </label>
                        <button type="button" class="jpf-menu-item-forget profiles-btn btn-secondary" data-key="${escapeHtml(k)}" aria-label="${escapeHtml(t('menuItems.forgetLabel', { name: item.name || k }))}">${t('menuItems.forget')}</button>
                        <span class="form-error jpf-menu-item-forget-error" style="display:none;">${t('menuItems.forgetFailed')}</span>
                    </div>`;
            }).join('');
            return `
                <p class="form-hint" style="margin-top:0;">${t('menuItems.hint', { name: escapeHtml(profile.profileName) })} ${t('menuItems.recent')}</p>
                <div id="edit-menu-items" class="jpf-menu-items" data-kept="${escapeHtml(JSON.stringify(kept))}">${rows || `<p class="form-hint">${t('menuItems.none')}</p>`}</div>`;
        },

        /// Says, by each item, when its plugin's changes aren't allowed for Restricted profiles.
        fillMenuItemNotes: function (container, token) {
            const notes = container.querySelectorAll('.jpf-menu-item-note');
            if (!notes.length) return Promise.resolve();
            return fetch(ApiClient.getUrl('plugins/homestead/household/plugins'), { headers: this.jsonHeaders(token) })
                .then(res => res.ok ? res.json() : [])
                .then(list => {
                    const allowed = {};
                    (list || []).forEach(p => { allowed[p.Name || p.name] = !!(p.ChangesAllowed !== undefined ? p.ChangesAllowed : p.changesAllowed); });
                    Array.prototype.forEach.call(notes, n => {
                        const plugin = n.getAttribute('data-plugin');
                        if (allowed[plugin] === false) {
                            n.textContent = t('menuItems.needsChanges', { plugin: plugin });
                            n.style.display = 'block';
                        }
                    });
                })
                .catch(() => { /* no notes */ });
        },

        /// The chosen keys, or undefined when the form has no such section.
        readAllowedMenuItems: function (container) {
            const box = container.querySelector('#edit-menu-items');
            if (!box) return undefined;
            const chosen = Array.prototype.filter.call(box.querySelectorAll('.jpf-menu-item-toggle'), i => i.checked)
                .map(i => i.getAttribute('data-key'));
            // 1.1.7: an allowed item that isn't listed (not seen lately, or forgotten) stays allowed.
            this._keptMenuItems(box).forEach(k => { if (chosen.indexOf(k) === -1) chosen.push(k); });
            return chosen;
        },

        /// Jellyfin's menu page, for an administrator outside a household: one line where
        /// Homestead's section would be, with the server's own words (admin.noProfiles), as
        /// an element of our own after the page's title.
        syncAdminNote: function () {
            const page = Array.from(document.querySelectorAll('#myPreferencesMenuPage'))
                .find(el => el.offsetParent !== null || el.classList.contains('is-active'));
            if (!page || page.querySelector('#jpf-admin-note')) return;
            const title = page.querySelector('.headerUsername');
            if (!title || !title.parentNode) return;
            const note = document.createElement('div');
            note.id = 'jpf-admin-note';
            note.className = 'jpf-admin-note verticalSection';
            const heading = document.createElement('h2');
            heading.className = 'sectionTitle jpf-admin-note-title';
            heading.textContent = t('admin.profilesTitle');
            const line = document.createElement('p');
            line.className = 'jpf-admin-note-text';
            line.textContent = t('admin.noProfiles');
            note.appendChild(heading);
            note.appendChild(line);
            title.parentNode.insertBefore(note, title.nextSibling);
        },

        /// Jellyfin's menu page: the profile's picture, name and Choose a picture, then
        /// Switch profile, at the top. For a Restricted profile, its PIN as On or Off (read
        /// only), and only the items it may use (an allowlist: anything else, a plugin's
        /// included, is hidden).
        syncMenuSection: function (account) {
            if (!account) return;
            const page = Array.from(document.querySelectorAll('#myPreferencesMenuPage'))
                .find(el => el.offsetParent !== null || el.classList.contains('is-active'));
            if (!page) return;
            const title = page.querySelector('.headerUsername');
            if (title && !page.querySelector('#jpf-menu-head')) {
                // Drawn again after a new picture: the rows of the last drawing go with it.
                Array.prototype.forEach.call(page.querySelectorAll('.jpf-menu-switch, .jpf-menu-pin'), el => el.remove());
                const head = document.createElement('div');
                head.id = 'jpf-menu-head';
                head.className = 'jpf-menu-head';
                head.innerHTML = `
                    <div class="jpf-menu-avatar${account.picture && account.transparent ? ' is-transparent' : ''}" style="${this.avatarFaceStyle(account.color, account.picture && account.transparent)}">${avatarInner(account.picture, account.initial, true)}</div>
                    <div class="jpf-menu-text">
                        <h2 class="sectionTitle jpf-menu-name">${escapeHtml(account.name)}</h2>
                        <button type="button" is="emby-button" class="raised jpf-menu-choose emby-button"><span>${account.picture ? t('avatar.changeAvatar') : t('avatar.chooseAvatar')}</span></button>
                    </div>`;
                // In "Change Kids' settings" the way back is Done, on the bar: no Switch profile.
                const managed = !!this.managedSession();
                const sw = document.createElement('a');
                sw.className = 'emby-button listItem-border jpf-keep jpf-menu-switch';
                sw.setAttribute('href', '#');
                sw.setAttribute('role', 'button');
                sw.innerHTML = `<div class="listItem"><span class="material-icons listItemIcon listItemIcon-transparent switch_account" aria-hidden="true"></span><div class="listItemBody"><div class="listItemBodyText">${t('switcher.switchProfile')}</div></div></div>`;
                title.classList.add('jpf-replaced-title');
                title.parentNode.insertBefore(head, title);
                if (!managed) title.parentNode.insertBefore(sw, title.nextSibling);
                if (account.role === 'restricted') {
                    const pin = document.createElement('div');
                    pin.className = 'jpf-keep jpf-menu-pin';
                    pin.innerHTML = `<div class="listItem"><span class="material-icons listItemIcon listItemIcon-transparent lock" aria-hidden="true"></span><div class="listItemBody"><div class="listItemBodyText">${account.hasPin ? t('menu.pinOn') : t('menu.pinOff')}</div><div class="listItemBodyText secondary">${t('menu.pinReadOnly')}</div></div></div>`;
                    const after = managed ? title : sw;
                    after.parentNode.insertBefore(pin, after.nextSibling);
                }
                head.querySelector('.jpf-menu-choose').addEventListener('click', (e) => {
                    e.preventDefault();
                    this.showOwnPictureDialog();
                });
                sw.addEventListener('click', (e) => {
                    e.preventDefault();
                    e.stopPropagation();
                    this.handleBubbleClick();
                });
                sw.addEventListener('keydown', (e) => {
                    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); sw.click(); }
                });
            }
            if (account.role === 'restricted' && !this.managedSession()) {
                // Everything a Restricted profile isn't offered, whoever added it.
                const allowed = '#jpf-menu-head, .jpf-keep, .lnkSubtitlePreferences, .lnkPlaybackPreferences';
                Array.prototype.forEach.call(page.querySelectorAll('a, button, .listItem, .verticalSection > div'), el => {
                    // An allowed item, inside one, or a container that holds one.
                    const keep = el.closest(allowed) || el.querySelector(allowed);
                    if (!keep) el.classList.add('jpf-restricted-hidden');
                });
            }
        },

        /// Jellyfin's Profile page: the profile's name, Homestead's picture when Jellyfin has
        /// none, and Add Image (and the picture itself) opening the picker.
        syncProfilePage: function (account) {
            if (!account) return;
            const page = Array.from(document.querySelectorAll('#userProfilePage'))
                .find(el => el.offsetParent !== null || el.classList.contains('is-active'));
            if (!page) return;
            const name = page.querySelector('h2.username');
            if (name && name.textContent !== account.name) name.textContent = account.name;
            const open = (e) => {
                e.preventDefault();
                e.stopPropagation();
                if (e.stopImmediatePropagation) e.stopImmediatePropagation();
                this.showOwnPictureDialog();
            };
            const add = page.querySelector('#btnAddImage');
            if (add && !add.getAttribute('data-jpf-picker')) {
                add.setAttribute('data-jpf-picker', '1');
                add.addEventListener('click', open, true);
            }
            const upload = page.querySelector('#uploadImage');
            if (upload && !upload.getAttribute('data-jpf-picker')) {
                upload.setAttribute('data-jpf-picker', '1');
                upload.addEventListener('click', open, true);
            }
            const image = page.querySelector('#image');
            if (image && account.picture && /avatar\.png/.test(image.style.backgroundImage || '')) {
                const src = safeImageSrc(account.picture);
                if (src) image.style.backgroundImage = 'url("' + src.replace(/&amp;/g, '&') + '")';
            }
        },

        /// For a Restricted profile, the parts other code draws that would only lead to a
        /// refusal (the guard refuses the change behind each): Jellyfin's SyncPlay button
        /// (joining a group is a change; ruling 7 Dec), and Jellyfin Enhanced's Seerr parts
        /// (the Discover tab and its header link, Seerr results in search and on
        /// detail pages, request buttons) and its navigation-drawer section. styles.css hides
        /// the same list for html.jpf-household-restricted (tests/js/homestead111.js keeps them
        /// equal); this marks what is on the page now as well, for a theme that sets display.
        /// Selectors: tests/upstream-selectors.json (Jellyfin Enhanced 12.19.0.0).
        syncRestrictedExtras: function () {
            if (!this.isRestrictedView()) return;
            Array.prototype.forEach.call(document.querySelectorAll(
                '.headerSyncButton, button[aria-controls="app-sync-play-menu"], ' +
                '#je-native-tab-btn-recommendations, #je-native-tab-link-recommendations, .je-nav-recommendations-item, ' +
                '#jellyseerr-search-icon, .jellyseerr-section, [data-jellyseerr-section], .jellyseerr-discovery-section, ' +
                '.jellyseerr-request-button, .jellyseerr-button-group'
            ), el => el.classList.add('jpf-restricted-hidden'));
        },

        /// Display, Home, Controls and Playback reached by a typed address, for a Restricted
        /// profile: a note in place of the form, or for Playback, only the audio language
        /// (saved as that one field, so nothing else is sent). The server refuses the rest
        /// anyway (RestrictedProfileGuard).
        syncRestrictedSettingsPage: function (hash, account) {
            if (!account || account.role !== 'restricted' || this.managedSession()) return;
            const page = Array.from(document.querySelectorAll('.page.userPreferencesPage'))
                .find(el => el.offsetParent !== null || el.classList.contains('is-active'));
            if (!page) return;
            const form = page.querySelector('form');
            if (!form) return;
            if (hash.indexOf('mypreferencesplayback') !== -1) {
                const audio = form.querySelector('#selectAudioLanguage');
                if (!audio) return;
                const field = audio.closest('.selectContainer') || audio.parentNode;
                Array.prototype.forEach.call(form.querySelectorAll('.verticalSection, .selectContainer, .checkboxContainer, .inputContainer, .fieldDescription, h2'), el => {
                    if (!el.contains(audio) && el !== field && !field.contains(el)) el.classList.add('jpf-restricted-hidden');
                });
                if (!form.getAttribute('data-jpf-audio-only')) {
                    form.setAttribute('data-jpf-audio-only', '1');
                    form.addEventListener('submit', (e) => {
                        e.preventDefault();
                        e.stopPropagation();
                        if (e.stopImmediatePropagation) e.stopImmediatePropagation();
                        this._saveAudioLanguage(form, audio.value);
                    }, true);
                }
                return;
            }
            if (!page.querySelector('.jpf-restricted-note')) {
                form.classList.add('jpf-restricted-hidden');
                const note = document.createElement('p');
                note.className = 'jpf-restricted-note';
                note.setAttribute('role', 'note');
                note.textContent = t('restricted.pageNote');
                form.parentNode.insertBefore(note, form);
            }
        },

        /// Saves only the audio language, as the apps do for a Restricted profile.
        _saveAudioLanguage: function (form, language) {
            const apiClient = ApiClient;
            const say = (text, bad) => {
                let msg = form.querySelector('.jpf-restricted-saved');
                if (!msg) {
                    msg = document.createElement('p');
                    msg.className = 'jpf-restricted-saved';
                    msg.setAttribute('role', 'status');
                    form.appendChild(msg);
                }
                msg.textContent = text;
                msg.classList.toggle('is-error', !!bad);
            };
            const userId = apiClient.getCurrentUserId();
            apiClient.getUser(userId)
                .then(user => {
                    const config = Object.assign({}, user.Configuration, { AudioLanguagePreference: language || '' });
                    return apiClient.updateUserConfiguration(userId, config);
                })
                .then(() => say(t('restricted.saved'), false))
                .catch(err => say(t('restricted.saveFailed', { reason: (err && err.message) || '' }), true));
        },

        /// The picker (the same dialog as Manage Profiles: the 48 avatars in their groups,
        /// the administrator's pictures, an upload when allowed, Surprise me and Done), for the
        /// signed-in account's own picture. Saved through me/picture when Done closes it.
        /// Choose a picture, for the account in use. `options.firstUse` (1.1.1): the
        /// first-use step, with `options.suggested` preselected and Keep my letter; anything
        /// but Done (Keep my letter, Escape, a click outside) keeps the letter, and either
        /// choice is synced, so it is never asked again.
        showOwnPictureDialog: function (options) {
            const opts = options || {};
            if (document.getElementById('jpf-own-picture')) return Promise.resolve();
            const apiClient = ApiClient;
            const token = apiClient && apiClient.accessToken && apiClient.accessToken();
            const account = this._currentAccount();
            if (!token || !account) return Promise.resolve();
            this.applyLook();
            return this.fetchAvatarLibrary(apiClient, token).then(library => {
                const host = document.createElement('div');
                host.id = 'jpf-own-picture';
                host.className = 'jpf-own-picture-host';
                host.innerHTML = this.renderAvatarPicker('own', library, account.picture, account.color, { enabled: !!account.transparent, color: account.color });
                document.body.appendChild(host);
                // 1.1.18: given the account's colour, so its preview starts on it; the server
                // gives a chosen cartoon its own colour (me/picture).
                const picker = this.initAvatarPicker(host, 'own', library, account.picture, null, { enabled: !!account.transparent, color: account.color });
                const sources = host.querySelector('#own-picture-sources');
                // How the dialog was closed, for the first-use step: Keep my letter here, else
                // the picker's own record (Done, Escape or a click outside).
                let how = null;
                if (opts.firstUse) {
                    host.classList.add('jpf-first-avatar');
                    const done = host.querySelector('#own-picture-done');
                    if (done) {
                        const keep = document.createElement('button');
                        keep.type = 'button';
                        keep.id = 'own-keep-letter';
                        keep.className = 'profiles-btn btn-secondary';
                        keep.textContent = t('avatar.keepLetter');
                        done.parentNode.insertBefore(keep, done);
                        keep.addEventListener('click', () => {
                            how = 'keep';
                            sources.classList.remove('is-open');
                            sources.classList.remove(this.TRAP_SURFACE_CLASS);
                        });
                    }
                    this._preselectAvatar(host, opts.suggested);
                }
                let finished = false;
                const finish = () => {
                    if (finished) return;
                    finished = true;
                    observer.disconnect();
                    const chosen = picker.get();
                    host.remove();
                    const picked = chosen.libraryId || (chosen.image && chosen.image !== account.picture && /^data:image\//.test(chosen.image));
                    // read when it closed, not set by a second Done listener,
                    // which a real click ran only after this had already decided.
                    const closedWith = how || (picker.closedBy && picker.closedBy());
                    if (opts.firstUse && !(closedWith === 'done' && picked)) {
                        this._keepLetter();
                        return;
                    }
                    if (picked) this._saveOwnPicture(chosen);
                };
                // The picker closes itself on Done, Escape and a click outside: whichever it is,
                // the dialog losing is-open is the end.
                const observer = new MutationObserver(() => {
                    if (!sources.classList.contains('is-open') && !document.getElementById('profiles-crop-dialog')) finish();
                });
                observer.observe(sources, { attributes: true, attributeFilter: ['class'] });
                const change = host.querySelector('#own-change-picture');
                if (change) change.click();
            });
        },

        _saveOwnPicture: function (chosen) {
            const apiClient = ApiClient;
            const body = chosen.libraryId
                ? { AvatarLibraryId: chosen.libraryId }
                : { ProfileImage: chosen.image, ProfileImageThumb: chosen.thumb || null };
            return fetch(apiClient.getUrl('plugins/homestead/me/picture'), {
                method: 'POST',
                headers: this.jsonHeaders(apiClient.accessToken()),
                body: JSON.stringify(body)
            })
                .then(res => res.ok ? res.json() : res.text().then(serverText).then(text => { throw new Error(text); }))
                .then(answer => {
                    const url = (answer && (answer.ProfileImage || answer.profileImage)) || null;
                    // 1.1.18: the colour Homestead gave a built-in cartoon, if it gave one.
                    const color = answer && (answer.AvatarColor || answer.avatarColor);
                    this._rememberOwnPicture(url, HEX_COLOR_RE.test(color || '') ? color : null);
                })
                .catch(err => this.showAlert(t('avatar.chooseAvatar'), t('menu.pictureSaveFailed', { reason: escapeHtml(this._pinWording((err && err.message) || '')) })));
        },

        /// Keep my letter, on the first-use step: the server writes avatar = "" (stamped).
        _keepLetter: function () {
            const apiClient = ApiClient;
            return fetch(apiClient.getUrl('plugins/homestead/me/first-avatar'), {
                method: 'POST',
                headers: this.jsonHeaders(apiClient.accessToken()),
                body: JSON.stringify({ KeepLetter: true })
            }).catch(() => { /* asked again on the next sign-in */ });
        },

        /// A built-in avatar to preselect (starter-…): one no one else in the household uses,
        /// if any are left. Null when there is none or the server can't say.
        fetchAvatarSuggestion: function (token) {
            const apiClient = ApiClient;
            return fetch(apiClient.getUrl('plugins/homestead/me/avatar-suggestion'), { headers: this.jsonHeaders(token) })
                .then(res => res.ok ? res.json() : null)
                .then(answer => {
                    const id = answer && (answer.AvatarId || answer.avatarId);
                    return /^starter-[a-z0-9-]+$/.test(id || '') ? id : null;
                })
                .catch(() => null);
        },

        /// Selects the built-in avatar `id` in a picker inside `container`, as a click on it.
        _preselectAvatar: function (container, id) {
            if (!container || !/^starter-[a-z0-9-]+$/.test(id || '')) return false;
            const btn = container.querySelector('.avatar-library-item[data-id="' + id + '"]');
            if (!btn) return false;
            btn.click();
            return true;
        },

        /// The first-use avatar step (1.1.1, spec part C): once per account per tab,
        /// after a profile is opened or the main account signs in. The server applies the
        /// spec's order (a synced choice, a built-in picture adopted, its own photo) and says
        /// whether to ask; if so, the picker opens with its suggestion preselected.
        checkFirstAvatar: function (account) {
            if (!account || this.managedSession()) return Promise.resolve();
            const key = 'jpf-first-avatar';
            try {
                if (sessionStorage.getItem(key) === account.id) return Promise.resolve();
                sessionStorage.setItem(key, account.id);
            } catch (e) { /* storage blocked: the server's answer still decides */ }
            const apiClient = ApiClient;
            return fetch(apiClient.getUrl('plugins/homestead/me/first-avatar'), {
                method: 'POST',
                headers: this.jsonHeaders(apiClient.accessToken()),
                body: '{}'
            })
                .then(res => res.ok ? res.json() : null)
                .then(answer => {
                    if (!answer || !(answer.Ask || answer.ask)) return;
                    if (this.normalizeGuid(ApiClient.getCurrentUserId()) !== account.id) return;
                    return this.showOwnPictureDialog({ firstUse: true, suggested: answer.Suggested || answer.suggested });
                })
                .catch(() => { /* not asked this time */ });
        },

        /// A new own picture, everywhere this page shows it, without a reload.
        /// `color` (1.1.18): the colour Homestead gave a built-in cartoon, which is opaque; null
        /// when the profile kept its own.
        _rememberOwnPicture: function (url, color) {
            const current = this.normalizeGuid(ApiClient.getCurrentUserId());
            const apply = (p) => {
                p.profileImage = url;
                if (color) { p.avatarColor = color; p.transparentAvatar = false; }
            };
            try {
                const list = JSON.parse(localStorage.getItem('jellyfin_profiles_cached_list') || 'null');
                if (Array.isArray(list)) {
                    list.forEach(p => { if (p && this.normalizeGuid(p.profileUserId) === current) apply(p); });
                    localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(list));
                }
            } catch (e) { /* storage blocked */ }
            try {
                const info = JSON.parse(this._sessionGet('jellyfin_profiles_active_info') || 'null');
                if (info) { apply(info); this._sessionSet('jellyfin_profiles_active_info', JSON.stringify(info)); }
            } catch (e) { /* storage blocked */ }
            const head = document.getElementById('jpf-menu-head');
            if (head) head.remove();
            const btn = document.querySelector('.headerUserButton');
            const src = url ? safeImageSrc(thumbSrc(url)) : '';
            if (btn && src) this._paintHeaderButton(btn, src);
            const mui = document.querySelector('button[aria-controls="app-user-menu"] .MuiAvatar-root');
            if (mui && src && !mui.querySelector('img')) this._paintMuiAvatar(mui, src);
            const image = document.querySelector('#userProfilePage #image');
            if (image && url) image.style.backgroundImage = 'url("' + safeImageSrc(url).replace(/&amp;/g, '&') + '")';
            this.invalidateProfileCache();
            this._homesteadHash = null;
            this._homesteadAccountFor = null;
        },

        // ── "Change Kids' settings" (1.1.1) ─────────────────────────────
        // The main account or a Full profile, with the household PIN, opens a short-lived
        // managed session as a Restricted profile, in which it may change what any ordinary
        // account can. Both sessions are kept in sessionStorage, so closing the browser
        // forgets them; the server ends the managed one 15 minutes after its last use.

        MANAGED_KEY: 'jellyfin_profiles_managed',

        /// The managed session in use on this page, or null: its profile, name and token, and
        /// the session to return to.
        managedSession: function () {
            // Read once per page: a managed session starts and ends with a reload, and this is
            // asked on the route poll (tests/js/routetick.js).
            if (this._managedRaw === undefined) {
                try { this._managedRaw = JSON.parse(sessionStorage.getItem(this.MANAGED_KEY) || 'null'); } catch (e) { this._managedRaw = null; }
            }
            const state = this._managedRaw;
            if (!state || !state.token) return null;
            try {
                if (this.normalizeGuid(ApiClient.getCurrentUserId()) !== this.normalizeGuid(state.profileId)) return null;
                if (ApiClient.accessToken() !== state.token) return null;
            } catch (e) { return null; }
            return state;
        },

        startManagedSettings: function (profile, onError) {
            const apiClient = ApiClient;
            const masterState = this.readMasterState();
            if (!masterState || !masterState.token) return;
            fetch(apiClient.getUrl('plugins/homestead/manage/start'), {
                method: 'POST',
                headers: this.jsonHeaders(masterState.token),
                body: JSON.stringify({ ProfileId: profile.profileUserId, HouseholdPin: this.masterPin || null })
            })
                .then(res => res.ok ? res.json() : res.text().then(serverText).then(text => { throw new Error(text); }))
                .then(data => {
                    // 1.1.2.5: the profile session this was opened from (Who's Watching set it
                    // aside when it opened), so Done can go straight back to it.
                    const prior = this._resumeState && !this._resumeState.closeOnly ? this._resumeState : null;
                    // 1.1.10 (decided part): who to return to is kept, but not
                    // the token to return with: that stays in memory only (_managedReturn). After
                    // the reload, Done goes back with the session this tab already keeps for that
                    // account (_managedReturnToken), or to Who's Watching.
                    const state = {
                        profileId: data.UserId || data.userId,
                        profileName: data.ProfileName || data.profileName || profile.profileName,
                        token: data.AccessToken || data.accessToken,
                        returnUserId: apiClient.getCurrentUserId(),
                        returnInfo: prior && prior.info ? prior.info : null
                    };
                    this._managedReturn = { userId: this.normalizeGuid(state.returnUserId), token: apiClient.accessToken() };
                    if (!this.updateStoredCredentials(state.token, state.profileId)) {
                        this._endSession(state.token);
                        throw new Error(t('switcher.notSavedBody'));
                    }
                    try { sessionStorage.setItem(this.MANAGED_KEY, JSON.stringify(state)); } catch (e) { /* blocked */ }
                    this._managedRaw = state;
                    apiClient.setAuthenticationInfo(state.token, state.profileId);
                    this._reloading = true;
                    window.location.hash = '#/mypreferencesmenu';
                    window.location.reload();
                })
                .catch(err => {
                    const text = t('manage.couldNotOpen', { name: escapeHtml(profile.profileName), reason: escapeHtml(this._pinWording((err && err.message) || '')) });
                    if (typeof onError === 'function') onError(text);
                    else this.showAlert(t('manage.changeSettings', { name: escapeHtml(profile.profileName) }), text);
                });
        },

        /// Where Done lands, for the page it reloads into: { profileId, userId, at }. No token.
        MANAGED_RETURN_KEY: 'jellyfin_profiles_managed_return',

        /// How long after Done the reloaded page may still land on Edit Profile.
        MANAGED_RETURN_MS: 120000,

        /// Done: ends the managed session on the server and goes back to the session that
        /// opened it. 1.1.2.5 (owner, 8 Dec): straight back to that session, with no Who's
        /// Watching and no PIN, on the profile's Edit Profile page in Manage Profiles, where
        /// "Change <name>'s settings" was opened. When that session can't be restored (it has
        /// ended, or the tab no longer holds it), Who's Watching, as before.
        endManagedSettings: function () {
            let state = null;
            try { state = JSON.parse(sessionStorage.getItem(this.MANAGED_KEY) || 'null'); } catch (e) { /* blocked */ }
            const apiClient = ApiClient;
            const returnToken = state ? this._managedReturnToken(state) : null;
            this._managedReturn = null;
            let returnLocked = false;
            const restore = (backToOwn) => {
                try { sessionStorage.removeItem(this.MANAGED_KEY); } catch (e) { /* blocked */ }
                this._managedRaw = null;
                if (state && returnToken && state.returnUserId && !returnLocked) {
                    this.updateStoredCredentials(returnToken, state.returnUserId);
                    try { apiClient.setAuthenticationInfo(returnToken, state.returnUserId); } catch (e) { /* reloading anyway */ }
                    if (backToOwn) {
                        // The session in use again, as Who's Watching would have marked it, so
                        // the reloaded page doesn't ask who's watching.
                        this._sessionSet(this.config.activeSessionKey, returnToken);
                        if (state.returnInfo) this._sessionSet('jellyfin_profiles_active_info', state.returnInfo);
                        try {
                            sessionStorage.setItem(this.MANAGED_RETURN_KEY, JSON.stringify({
                                profileId: this.normalizeGuid(state.profileId),
                                userId: this.normalizeGuid(state.returnUserId),
                                at: Date.now()
                            }));
                        } catch (e) { /* blocked: Who's Watching, as before */ }
                    }
                }
                this._reloading = true;
                this.reloadAtHome();
            };
            if (!state || !state.token) { restore(false); return Promise.resolve(); }
            return fetch(apiClient.getUrl('plugins/homestead/manage/end'), {
                method: 'POST',
                headers: this.getAuthHeaders(state.token),
                keepalive: true
            }).catch(() => null)
                .then(() => this._returnSessionAlive(state, returnToken))
                .then(alive => {
                    // 1.1.11: a main session the web locked (the managed session outlived its
                    // unlocked window) is never put back in use: Who's Watching or sign-in instead.
                    if (alive === 'locked') { returnLocked = true; restore(false); return; }
                    restore(alive === true);
                });
        },

        /// 1.1.10: the token Done goes back with, never read from the managed
        /// state: this page's memory when the managed session was opened here, else the session
        /// the tab already keeps for that account (the main account's kept session, or the
        /// profile session Who's Watching marked). Never the managed token. Null: Who's Watching.
        _managedReturnToken: function (state) {
            const who = this.normalizeGuid((state && state.returnUserId) || '');
            if (!who) return null;
            const managedToken = state && state.token;
            const usable = t => (typeof t === 'string' && t && t !== managedToken) ? t : null;
            if (this._managedReturn && this._managedReturn.userId === who && usable(this._managedReturn.token)) return this._managedReturn.token;
            const main = this._readMainToken();
            if (main && this.normalizeGuid(main.userId) === who && usable(main.token)) return main.token;
            return usable(this._sessionGet(this.config.activeSessionKey));
        },

        /// Whether the session a managed one was opened from still stands (Jellyfin answers
        /// for it with that token). Anything else, a network failure included, is no.
        _returnSessionAlive: function (state, token) {
            if (!state || !token || !state.returnUserId) return Promise.resolve(false);
            return fetch(ApiClient.getUrl('Users/' + this.normalizeGuid(state.returnUserId)), {
                headers: this.getAuthHeaders(token),
                cache: 'no-store'
            }).then(res => {
                if (res && res.ok) return true;
                // 1.1.11: 'locked': the server locked it (403 main-session-locked).
                const code = res && res.headers && typeof res.headers.get === 'function' ? res.headers.get('X-Homestead-Refusal') : null;
                return code === 'main-session-locked' ? 'locked' : false;
            }).catch(() => false);
        },

        /// On the page Done reloaded into: Manage Profiles, open at the profile's Edit Profile.
        /// Once, for the account Done went back to, within MANAGED_RETURN_MS; otherwise the
        /// mark is dropped and nothing happens. True when it is opening.
        _landAfterManaged: function () {
            if (this._managedReturnDone) return false;
            let mark = null;
            try { mark = JSON.parse(sessionStorage.getItem(this.MANAGED_RETURN_KEY) || 'null'); } catch (e) { mark = null; }
            // Looked at once per page unless there is a mark waiting for the sign-in (route poll).
            if (!mark) { this._managedReturnDone = true; return false; }
            let current = '';
            try { current = this.normalizeGuid(ApiClient.getCurrentUserId() || ''); } catch (e) { return false; }
            // Not signed in yet on this tick, or Jellyfin hasn't drawn its first page: the mark
            // waits. Opened during Jellyfin's start, the list's request was cut off by its own
            // navigation, and the failure dropped the household's main account from the browser
            // (staging, 8 Dec), as the first-use step's wait for viewshow already says.
            // Nor while the address is still home.html, which Jellyfin replaces with home by
            // loading the page again (the reload Done ends with lands there first).
            if (!current || !this._viewShowFired || /home\.html/.test(window.location.hash || '')) return false;
            this._managedReturnDone = true;
            const fresh = typeof mark.at === 'number' && Date.now() - mark.at >= 0 && Date.now() - mark.at < this.MANAGED_RETURN_MS;
            if (current !== this.normalizeGuid(mark.userId || '') || !fresh || !mark.profileId || !this.readMasterState()) {
                try { sessionStorage.removeItem(this.MANAGED_RETURN_KEY); } catch (e) { /* blocked */ }
                return false;
            }
            // The mark stays until Edit Profile is open (_openLandingEdit): a page Jellyfin loads
            // again, or a list request cut off, tries again within the two minutes.
            this._landOnEdit = this.normalizeGuid(mark.profileId);
            // The household PIN went with the reloads: the first Save asks for it.
            this._pinOnSave = true;
            this.isManageMode = true;
            this.handleBubbleClick();
            return true;
        },

        /// The household PIN, asked for once in a dialog of its own over the form, then onOk.
        /// For Save after Done (1.1.2.5): the PIN is kept in memory only, and the managed
        /// session's reloads dropped it.
        _askHouseholdPin: function (onOk) {
            const masterState = this.readMasterState();
            const main = (this.currentProfiles || []).find(p => p && p.isMaster && !p.isHomestead);
            if (!masterState || !main) { onOk(); return; }
            const old = document.getElementById('profiles-household-pin-dialog');
            if (old) old.remove();
            const dialog = document.createElement('div');
            dialog.id = 'profiles-household-pin-dialog';
            dialog.className = 'jpf-trap-surface jpf-dialog-backdrop';
            dialog.style.zIndex = String(DIALOG_Z);
            dialog.innerHTML = `<div class="jpf-dialog jpf-dialog-pin" role="dialog" aria-modal="true">${this._pinPadHtml({
                profile: main, title: t('pin.enterMasterPin'),
                inputId: 'profiles-household-pin', errorId: 'profiles-household-pin-error',
                cancelId: 'profiles-household-pin-cancel', cancelLabel: t('common.cancel'),
                submitId: 'profiles-household-pin-submit', submitLabel: t('common.submit'),
                forgot: true
            })}</div>`;
            document.body.appendChild(dialog);
            this._bindPinForgot(dialog);
            const pinInput = dialog.querySelector('#profiles-household-pin');
            const err = dialog.querySelector('#profiles-household-pin-error');
            const pad = this._bindPinPad(dialog, pinInput);
            let busy = false;
            const close = () => dialog.remove();
            const fail = (msg) => {
                busy = false;
                err.textContent = msg || t('pin.incorrectMasterPin');
                err.style.display = 'block';
                pinInput.value = '';
                pad.error(true);
            };
            const send = () => {
                const pin = String(pinInput.value || '');
                if (busy || !pin) return;
                busy = true;
                pad.lock(true);
                fetch(ApiClient.getUrl('plugins/homestead/verify-pin'), {
                    method: 'POST',
                    headers: this.jsonHeaders(masterState.token),
                    body: JSON.stringify({ profileId: main.profileUserId, pin: pin, household: true })
                })
                    .then(res => {
                        if (res.ok) {
                            this.masterPin = pin;
                            this._pinOnSave = false;
                            close();
                            onOk();
                            return null;
                        }
                        return res.text().then(serverText).then(text => fail(this._pinWording((text || '').trim())));
                    })
                    .catch(() => fail());
            };
            dialog.querySelector('#profiles-household-pin-cancel').addEventListener('click', close);
            dialog.querySelector('#profiles-household-pin-submit').addEventListener('click', send);
            pinInput.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); send(); } if (e.key === 'Escape') close(); });
            pinInput.addEventListener('input', () => { if (/^[0-9]{4}$/.test(pinInput.value)) send(); });
            pinInput.focus();
        },

        /// The bar across the top while a managed session is in use. Its state is checked
        /// with the server once per page: one that has ended is left at once.
        syncManagedBar: function () {
            const state = this.managedSession();
            const bar = document.getElementById('jpf-managed-bar');
            const root = document.documentElement;
            if (!state) {
                if (bar) bar.remove();
                if (root && root.classList) root.classList.remove('jpf-managed-session');
                // A managed session left behind by a sign-out or another account: forgotten.
                try {
                    const stale = this._managedRaw;
                    if (stale && ApiClient && ApiClient.getCurrentUserId && ApiClient.getCurrentUserId()
                        && this.normalizeGuid(ApiClient.getCurrentUserId()) !== this.normalizeGuid(stale.profileId)
                        && this.normalizeGuid(ApiClient.getCurrentUserId()) !== this.normalizeGuid(stale.returnUserId)) {
                        sessionStorage.removeItem(this.MANAGED_KEY);
                        this._managedRaw = null;
                    }
                } catch (e) { /* blocked */ }
                return;
            }
            if (root && root.classList) root.classList.add('jpf-managed-session');
            if (bar) return;
            const el = document.createElement('div');
            el.id = 'jpf-managed-bar';
            el.className = 'jpf-managed-bar';
            el.setAttribute('role', 'region');
            el.setAttribute('aria-label', t('manage.bar', { name: state.profileName || '' }));
            el.innerHTML = `<span class="jpf-managed-text">${escapeHtml(t('manage.bar', { name: state.profileName || '' }))}</span><span class="jpf-managed-dot" aria-hidden="true">·</span><button type="button" class="jpf-managed-done">${t('common.done')}</button>`;
            el.querySelector('.jpf-managed-done').addEventListener('click', () => this.endManagedSettings());
            document.body.appendChild(el);
            if (!this._managedChecked) {
                this._managedChecked = true;
                fetch(ApiClient.getUrl('plugins/homestead/manage/state'), { headers: this.getAuthHeaders(state.token), cache: 'no-store' })
                    .then(res => res.ok ? res.json() : null)
                    .then(answer => {
                        if (answer && (answer.Managed === false || answer.managed === false)) this.endManagedSettings();
                    })
                    .catch(() => null);
            }
        },

        /// A Restricted profile has no keyboard shortcuts into settings panels a plugin adds
        /// ("?" opens one in some): the key is not passed on while it is in use.
        _bindRestrictedKeys: function () {
            if (this._restrictedKeysBound) return;
            this._restrictedKeysBound = true;
            window.addEventListener('keydown', (e) => {
                if (e.key !== '?') return;
                const root = document.documentElement;
                if (!root || !root.classList || !root.classList.contains('jpf-household-restricted')) return;
                const target = e.target;
                const typing = target && (target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(target.tagName || ''));
                if (typing) return;
                e.preventDefault();
                e.stopPropagation();
                if (e.stopImmediatePropagation) e.stopImmediatePropagation();
            }, true);
        },

        /// On every route check: the sign-in screen forgets the previous account, and home
        /// fetches the list Who's Watching opens with, ahead of time. (1.1.5: the floating
        /// switcher button this once placed is gone; isMenuLocation had been a constant true
        /// since 1.1.1, so the button code could never run.)
        evaluateFloatingBubbleVisibility: function (viewType) {
            // Nobody is signed in here, whatever storage says — see isSignIn in checkRoute.
            // Forget the previous account the first time the screen is seen, exactly as
            // validateSessionState would have on a reload: its profile session, its master,
            // and the in-memory list, which would otherwise be the next account's first grid
            // (and, through _syncMasterFromProfiles, its master).
            if (viewType === 'signin') {
                if (!this._signInScreenCleared) {
                    this._signInScreenCleared = true;
                    // Signed out: the kept main session is ended on the server and forgotten,
                    // so nothing on this browser goes on holding the main account. 1.1.5: unless it is the session that was in use, which Jellyfin's own
                    // Sign Out has just ended (ending it again was a 401: main, a profile, then
                    // the main account again, whose new session is the kept one).
                    const kept = this._readMainToken();
                    if (kept && kept.token !== this._lastTokenInUse) this._endSession(kept.token);
                    this._forgetMainToken();
                    try { localStorage.removeItem(this.config.masterStorageKey); } catch (e) { /* blocked */ }
                    this.clearProfileSession();
                    this.invalidateProfileCache();
                }
                return;
            }
            this._signInScreenCleared = false;
            try { this._lastTokenInUse = ApiClient.accessToken() || this._lastTokenInUse; } catch (e) { /* no client yet */ }
            // The list the switcher opens with, ahead of time.
            if (viewType === 'home' && !this._profilePrefetchPending) this._prefetchProfiles();
        },

        // Fetches /list using the master token and caches the result in this.cachedProfiles.
        // Called proactively by evaluateFloatingBubbleVisibility; the cached result is
        // consumed by fetchAndRenderProfiles for instant, flash-free overlay display.
        _prefetchProfiles: function () {
            if (this._profilePrefetchPending || (this.cachedProfiles && this.cachedProfiles.length)) return;
            // With the gate off the button stands without a profile session, so this is
            // reached on every home tick before any master state exists — a storage read and
            // a JSON.parse twice a second, for nothing. Back off three seconds after finding
            // none, the same interval the header searches use.
            if (this._prefetchNoMasterAt && Date.now() - this._prefetchNoMasterAt < 3000) return;
            const masterState = this.readMasterState();
            if (!masterState || !masterState.token) {
                this._prefetchNoMasterAt = Date.now();
                return;
            }
            this._prefetchNoMasterAt = 0;

            this._profilePrefetchPending = true;
            const url = ApiClient.getUrl('plugins/homestead/list');
            fetch(url, { headers: this.getAuthHeaders(masterState.token) })
                .then(res => {
                    if (!res.ok) throw new Error();
                    return res.json();
                })
                .then(profiles => {
                    const normalized = this.normalizeProfiles(profiles);
                    this.cachedProfiles = normalized;
                    localStorage.setItem('jellyfin_profiles_cached_list', JSON.stringify(normalized));
                this._homesteadAccountFor = null;
                    this._householdMarkFor = null;
                    this._profilePrefetchPending = false;

                    // Sync sessionStorage if matches current active user
                    const currentUserId = ApiClient.getCurrentUserId();
                    if (currentUserId) {
                        const currentProfile = normalized.find(p => this.normalizeGuid(p.profileUserId) === this.normalizeGuid(currentUserId));
                        if (currentProfile) {
                            const info = {
                                name: currentProfile.profileName,
                                color: currentProfile.avatarColor || DEFAULT_AVATAR_COLOR,
                                initial: currentProfile.avatarInitial || (currentProfile.profileName ? currentProfile.profileName.charAt(0).toUpperCase() : 'P'),
                                profileImage: currentProfile.profileImage || null,
                                transparent: !!currentProfile.transparentAvatar
                            };
                            this._sessionSet('jellyfin_profiles_active_info', JSON.stringify(info));
                        }
                    }
                })
                .catch(() => { this._profilePrefetchPending = false; });
        },

        /// Opens the profile selector over whatever page the user is on.
        ///
        /// Every entry point routes through here — the header bubble, the sidebar link, the
        /// user-menu item and the profile page — so they cannot drift apart. There is no
        /// page reload: the overlay is drawn on top of the current view, which is what
        /// removed the white flash the old reload-based button caused.
        handleBubbleClick: function () {
            // Every entry point into the switcher funnels through here, so this is where the
            // emergency disable has to hold. An entry that survived the teardown — a menu row
            // a theme rebuilt, say — must not be able to raise the gate again.
            if (this._panicDisabled) return;
            // Nor for an administrator outside a household (1.1.1.1).
            if (this._isAdminOutsideHousehold()) return;

            // Opening the switcher deliberately is a reversible act, so remember enough to
            // undo it. Nothing is signed out and no credentials change — the list is fetched
            // with the session in use, which the server resolves to its household — so
            // backing out costs no PIN and no reload. Without this there is no way off the
            // picker at all once it is open, which on a TV means the Back button lands on a
            // dead end.
            //
            // This used to put the master's credentials back in memory first, on the belief
            // that a profile's token could not list its siblings. /list resolves the caller's
            // master and always could; the swap only meant the master account was live
            // behind the picker for as long as it was open.
            const priorUserId = ApiClient.getCurrentUserId();
            const priorToken = this._sessionGet(this.config.activeSessionKey);
            this._resumeState = (priorToken && priorUserId)
                ? {
                    token: priorToken,
                    userId: priorUserId,
                    info: this._sessionGet('jellyfin_profiles_active_info')
                }
                // No profile session marked active, which is the normal case in menu mode:
                // nobody passed through the gate. Closing is still a valid answer, and
                // without it there is no way off the picker at all.
                : { closeOnly: true };

            // 1.1.3: the profile session stays marked while Who's Watching is
            // open. It used to be dropped here, so a reload with the picker open came back as
            // the startup gate, which has no Cancel. Picking a profile marks the new one, and
            // Cancel puts back what was there. The route check knows the picker was opened on
            // purpose (_switcherOpen) and doesn't take it down as a stuck gate.
            this._switcherOpen = true;
            this.interceptHomeAndShowProfiles();
        },

        /// Puts back the profile that was active before the switcher was opened.
        ///
        /// Nothing was signed out to get here — handleBubbleClick only swapped the master's
        /// credentials into memory so the profile list could be fetched — so the profile's
        /// own token is still good and this needs neither a PIN nor a reload.
        resumePreviousProfile: function () {
            const prior = this._resumeState;
            if (!prior) return;
            this._resumeState = null;

            // closeOnly means there was no profile session to put back — the credentials
            // in play are already the right ones.
            if (!prior.closeOnly) {
                this._sessionSet(this.config.activeSessionKey, prior.token);
                if (prior.info) this._sessionSet('jellyfin_profiles_active_info', prior.info);

                this.updateStoredCredentials(prior.token, prior.userId);
                ApiClient.setAuthenticationInfo(prior.token, prior.userId);
            }

            this.isManageMode = false;
            this.masterPin = null;
            this.removeProfileOverlay();
            this.checkRoute();
        },

        injectStyles: function () {
            // Idempotent: a second evaluation of this script (a re-injected tag, a client
            // that loads it twice) would otherwise append a second full copy of the sheet.
            if (document.getElementById('jpf-styles')) return;

            const style = document.createElement('style');
            style.id = 'jpf-styles';
            // textContent, not innerHTML. A <style> element's contents are CSS, not markup,
            // so HTML-parsing them buys nothing and can only misread the text.
            style.textContent = HOMESTEAD_STYLES;
            document.head.appendChild(style);
        }
    };

    ProfilesPlugin.init();
})();
