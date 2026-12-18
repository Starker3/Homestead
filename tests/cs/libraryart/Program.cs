using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Homestead.Configuration;

// ─────────────────────────────────────────────────────────────────────────────
// safe library artwork.
//
// An age-limited account gets a My Media picture made only from titles it may open, with
// the library's name drawn on it, shared by every account with the same limits (a level).
// This harness covers the parts that decide, without Jellyfin running:
//   1. the level key: what an account's limits are, hashed; none for an account limited
//      only by library access (owner Q1: those get Jellyfin's picture);
//   2. which title a level's picture is made from: under 18, rated titles only; 18 and over,
//      rated first, then unrated (owner Q4); never a collection; never a title the
//      administrator ruled out;
//   3. what an image request is answered with (owner Q2: an unknown hs- tag, or no tag and
//      no identity, gets the text-only tile with the library's name);
//   4. the store: where pictures live, their content hash, 7 days (owner Q5).
// Reflection, so the harness builds before the types exist and fails instead.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  — " + detail)); }
}

const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
var asm = typeof(PluginConfiguration).Assembly;
Type T(string name) => asm.GetType("Jellyfin.Plugin.Homestead.LibraryArt." + name);
object Call(string type, string method, params object[] args)
{
    var t = T(type);
    var m = t?.GetMethods(Any).FirstOrDefault(x => x.Name == method && x.GetParameters().Length == args.Length);
    if (m == null) throw new MissingMethodException(type + "." + method + "/" + args.Length);
    return m.Invoke(null, args);
}
object Try(Func<object> f, out string error)
{
    try { error = null; return f(); }
    catch (Exception e) { error = (e is TargetInvocationException t && t.InnerException != null ? t.InnerException : e).GetType().Name + ": " + (e.InnerException ?? e).Message; return null; }
}
object Get(object o, string prop) => o?.GetType().GetProperty(prop, Any)?.GetValue(o);

Console.WriteLine();
Console.WriteLine("── 1. Levels ───────────────────────────────────────────────────");
Ok("the level type exists", T("SafeArtLevels") != null);
string Key(int? max, int? sub, string[] unrated, string[] blocked, string[] allowed)
    => (string)Try(() => Call("SafeArtLevels", "KeyOf", max, sub, unrated, blocked, allowed), out _);
var none = new string[0];
var kid12 = Key(12, null, new[] { "Movie", "Series" }, none, none);
Ok("an age limit is a level", !string.IsNullOrEmpty(kid12), kid12);
Ok("it is a short hex key (safe in a file name and a tag)", kid12 != null && System.Text.RegularExpressions.Regex.IsMatch(kid12, "^[0-9a-f]{16}$"), kid12);
Ok("the same limits give the same key", kid12 == Key(12, null, new[] { "Series", "Movie" }, none, none));
Ok("a different age is a different level", kid12 != Key(15, null, new[] { "Movie", "Series" }, none, none));
Ok("a sub-score counts", Key(12, 1, none, none, none) != Key(12, null, none, none, none));
Ok("which unrated kinds are blocked counts", Key(12, null, new[] { "Movie" }, none, none) != kid12);
Ok("unrated \"Other\" is ignored, as Jellyfin ignores it", Key(12, null, new[] { "Movie", "Series", "Other" }, none, none) == kid12);
Ok("blocked tags count, in any case and order, accents folded as Jellyfin does",
    Key(null, null, none, new[] { "Scary", "gore" }, none) == Key(null, null, none, new[] { "GORE", "scary" }, none)
    && Key(null, null, none, new[] { "Caf\u00e9" }, none) == Key(null, null, none, new[] { "cafe" }, none),
    Key(null, null, none, new[] { "Scary", "gore" }, none) + " " + Key(null, null, none, new[] { "GORE", "scary" }, none) + " " + Key(null, null, none, new[] { "Caf\u00e9" }, none) + " " + Key(null, null, none, new[] { "cafe" }, none));
Ok("a blocked tag and an allowed tag are different levels", Key(null, null, none, new[] { "x" }, none) != Key(null, null, none, none, new[] { "x" }));
Ok("blank tags are ignored", Key(null, null, none, new[] { " ", "" }, none) == null);
Ok("no limits at all: no level (Jellyfin's picture)", Key(null, null, none, none, none) == null);
Ok("only unrated \"Other\": no level", Key(null, null, new[] { "Other" }, none, none) == null);
var ratedOnly = T("SafeArtLevels")?.GetMethod("RatedOnly", Any);
Ok("under 18: rated titles only", ratedOnly != null && (bool)ratedOnly.Invoke(null, new object[] { (int?)17 }) && (bool)ratedOnly.Invoke(null, new object[] { (int?)0 }));
Ok("18 and over, or no age limit: unrated may be used too", ratedOnly != null && !(bool)ratedOnly.Invoke(null, new object[] { (int?)18 }) && !(bool)ratedOnly.Invoke(null, new object[] { (int?)null }));

Console.WriteLine();
Console.WriteLine("── 2. Which title ──────────────────────────────────────────────");
var factsType = T("TitleFacts");
Ok("the title facts type exists", factsType != null);
object Facts(string id, bool rated, bool allowed, bool collection = false, bool never = false, bool image = true)
{
    var f = Activator.CreateInstance(factsType, true);
    factsType.GetProperty("Id", Any).SetValue(f, Guid.Parse(id.PadLeft(32, '0')));
    factsType.GetProperty("Rated", Any).SetValue(f, rated);
    factsType.GetProperty("Allowed", Any).SetValue(f, allowed);
    factsType.GetProperty("Collection", Any).SetValue(f, collection);
    factsType.GetProperty("NeverUse", Any).SetValue(f, never);
    factsType.GetProperty("HasPicture", Any).SetValue(f, image);
    return f;
}
Guid? Choose(int? max, params object[] facts)
{
    if (factsType == null) return null;
    var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(factsType));
    foreach (var f in facts) list.Add(f);
    return (Guid?)Try(() => Call("SafeArtRules", "Choose", list, max), out _);
}
Guid G(string id) => Guid.Parse(id.PadLeft(32, '0'));
if (factsType != null)
{
    Ok("the first rated, allowed title is used", Choose(12, Facts("1", rated: false, allowed: true), Facts("2", rated: true, allowed: true), Facts("3", rated: true, allowed: true)) == G("2"));
    Ok("a title the level may not open is never used", Choose(12, Facts("1", rated: true, allowed: false)) == null);
    Ok("under 18, an unrated title is never used, even if Jellyfin would allow it", Choose(12, Facts("1", rated: false, allowed: true)) == null);
    Ok("18 and over, rated comes first", Choose(18, Facts("1", rated: false, allowed: true), Facts("2", rated: true, allowed: true)) == G("2"));
    Ok("18 and over, an unrated title is used when there's no rated one", Choose(18, Facts("1", rated: false, allowed: true), Facts("2", rated: true, allowed: false)) == G("1"));
    Ok("a tags-only level (no age) may use an unrated title too", Choose(null, Facts("1", rated: false, allowed: true)) == G("1"));
    Ok("never a collection (its art can show any of its titles)", Choose(18, Facts("1", rated: true, allowed: true, collection: true)) == null);
    Ok("never a title the administrator ruled out", Choose(18, Facts("1", rated: true, allowed: true, never: true), Facts("2", rated: true, allowed: true)) == G("2"));
    Ok("never a title with no picture of its own", Choose(18, Facts("1", rated: true, allowed: true, image: false)) == null);
    Ok("nothing qualifies: no title (the text tile)", Choose(12) == null);
}

Console.WriteLine();
Console.WriteLine("── 3. What an image request gets ───────────────────────────────");
var callerType = T("ArtCaller");
var answerType = T("ArtAnswer");
Ok("the caller and answer types exist", callerType != null && answerType != null);
string Decide(string tag, string caller, string level, params string[] knownHashes)
{
    if (callerType == null) return null;
    var c = Enum.Parse(callerType, caller);
    Func<string, bool> known = h => knownHashes.Contains(h);
    // Jellyfin's real tag for the picture, in these checks: "3f2a".
    Func<string, bool> real = t => t == "3f2a";
    var r = Try(() => Call("SafeArtServing", "Decide", tag, c, level, known, real), out var err);
    if (r == null) return "error " + err;
    return Get(r, "Answer") + (Get(r, "Level") is string l ? ":" + l : "") + (Get(r, "Hash") is string h ? "#" + h : "");
}
if (callerType != null)
{
    Ok("a restricted caller gets its level's picture, whatever the tag",
        Decide("3f2a", "Restricted", "aaaaaaaaaaaaaaaa") == "Level:aaaaaaaaaaaaaaaa" && Decide(null, "Restricted", "aaaaaaaaaaaaaaaa") == "Level:aaaaaaaaaaaaaaaa",
        Decide("3f2a", "Restricted", "aaaaaaaaaaaaaaaa"));
    Ok("an hs- tag Homestead made gets that picture (a browser's <img>, which sends no identity)",
        Decide("hs-0123456789abcdef", "None", null, "0123456789abcdef") == "Picture#0123456789abcdef", Decide("hs-0123456789abcdef", "None", null, "0123456789abcdef"));
    Ok("an unknown hs- tag gets the text tile", Decide("hs-ffffffffffffffff", "None", null) == "TextTile");
    Ok("no tag and no identity gets the text tile", Decide(null, "None", null) == "TextTile" && Decide("", "None", null) == "TextTile");
    Ok("an identity Homestead can't resolve gets the text tile (fails closed)", Decide(null, "Unknown", null) == "TextTile" && Decide("3f2a", "Unknown", null) == "TextTile");
    Ok("an adult gets Jellyfin's picture", Decide("3f2a", "Unrestricted", null) == "Jellyfin" && Decide(null, "Unrestricted", null) == "Jellyfin");
    Ok("an account limited only by library access gets Jellyfin's picture", Decide("3f2a", "LibraryOnly", null) == "Jellyfin");
    Ok("an API key gets Jellyfin's picture (an integration, not a child's app)", Decide(null, "ApiKey", null) == "Jellyfin");
    Ok("Jellyfin's own tag with no identity gets Jellyfin's picture (only unrestricted answers carry it)", Decide("3f2a", "None", null) == "Jellyfin");
    // Jellyfin never checks a tag; any non-empty one only turns on the year-long
    // cache. "?tag=1" with no token got the real collage.
    Ok("any other tag with no identity gets the text tile, not Jellyfin's picture", Decide("1", "None", null) == "TextTile" && Decide("anything", "None", null) == "TextTile");
    Ok("an adult asking for an hs- picture gets that picture, never Jellyfin's under a Homestead tag", Decide("hs-0123456789abcdef", "Unrestricted", null, "0123456789abcdef") == "Picture#0123456789abcdef");
    Ok("a restricted caller with an hs- tag still gets its own level", Decide("hs-0123456789abcdef", "Restricted", "bbbbbbbbbbbbbbbb", "0123456789abcdef") == "Level:bbbbbbbbbbbbbbbb");
}

Console.WriteLine();
Console.WriteLine("── 4. The store ────────────────────────────────────────────────");
var storeType = T("SafeArtStore");
Ok("the store type exists", storeType != null);
var dir = Path.Combine(Path.GetTempPath(), "hs-libart-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
try
{
    if (storeType != null)
    {
        var now = new DateTime(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        Func<DateTime> clock = () => now;
        var store = Activator.CreateInstance(storeType, Any, null, new object[] { dir, clock }, null);
        object S(string m, params object[] a) => storeType.GetMethods(Any).First(x => x.Name == m && x.GetParameters().Length == a.Length).Invoke(store, a);
        var lib = Guid.NewGuid();
        var title = Guid.NewGuid();
        var path = (string)S("PathFor", lib, "aaaaaaaaaaaaaaaa");
        Ok("a level's picture is drawn at library-art-safe/<library>/<level>.png",
            path == Path.Combine(dir, "library-art-safe", lib.ToString("N"), "aaaaaaaaaaaaaaaa.png"), path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
        var entry = S("Record", lib, "aaaaaaaaaaaaaaaa", (Guid?)title, false);
        var hash = (string)Get(entry, "Hash");
        Ok("recording it gives a content hash (16 hex)", hash != null && System.Text.RegularExpressions.Regex.IsMatch(hash, "^[0-9a-f]{16}$"), hash);
        Ok("with the source title and the time", (Guid?)Get(entry, "SourceId") == title && (DateTime)Get(entry, "CreatedUtc") == now);
        // served from a file named by its hash, so an hs- address always gets
        // the bytes it names, even while that level's next picture is being drawn.
        var served = (string)S("FileOf", entry);
        Ok("it is kept as <library>/<hash>.png, and the drawing file is gone",
            served == Path.Combine(dir, "library-art-safe", lib.ToString("N"), hash + ".png") && File.Exists(served) && !File.Exists(path), served);
        var again = new object[] { dir, clock };
        var store2 = Activator.CreateInstance(storeType, Any, null, again, null);
        var found = storeType.GetMethods(Any).First(x => x.Name == "Find" && x.GetParameters().Length == 2).Invoke(store2, new object[] { lib, "aaaaaaaaaaaaaaaa" });
        Ok("the index survives a restart", found != null && (string)Get(found, "Hash") == hash);
        var byHash = storeType.GetMethods(Any).First(x => x.Name == "FindByHash").Invoke(store2, new object[] { hash });
        Ok("and a picture is found by its hash", byHash != null && (Guid)Get(byHash, "LibraryId") == lib);
        Ok("an unknown hash finds nothing", storeType.GetMethods(Any).First(x => x.Name == "FindByHash").Invoke(store2, new object[] { "ffffffffffffffff" }) == null);
        Ok("a hash that isn't 16 hex finds nothing (no path from a tag)", storeType.GetMethods(Any).First(x => x.Name == "FindByHash").Invoke(store2, new object[] { "../../x" }) == null);
        Ok("fresh today", (bool)S("IsFresh", entry));
        now = now.AddDays(6.9);
        Ok("fresh for 7 days", (bool)S("IsFresh", entry));
        now = now.AddDays(0.2);
        Ok("stale after 7 days", !(bool)S("IsFresh", entry));
        File.WriteAllBytes(path, new byte[] { 9, 9, 9 });
        Ok("drawing the next picture leaves the hashed file as it was", File.ReadAllBytes(served).SequenceEqual(new byte[] { 1, 2, 3, 4 }));
        var newer = S("Record", lib, "aaaaaaaaaaaaaaaa", (Guid?)title, false);
        Ok("a new picture has a new hash (so a new URL)", (string)Get(newer, "Hash") != hash);
        Ok("and the old hash no longer finds it", S("FindByHash", hash) == null);
        Ok("and its file, no longer used, is removed", !File.Exists(served));
        var textPath = (string)S("TextPathFor", lib);
        Ok("the library's text tile is drawn at its own file", textPath == Path.Combine(dir, "library-art-safe", lib.ToString("N"), "text.png"), textPath);
        File.WriteAllBytes(textPath, new byte[] { 7 });
        var text = S("Record", lib, "text", (Guid?)null, true);
        Ok("the text tile is recorded as text, with no source title", (bool)Get(text, "Text") && Get(text, "SourceId") == null);
        var levelText = (string)S("PathFor", lib, "bbbbbbbbbbbbbbbb");
        File.WriteAllBytes(levelText, new byte[] { 7 });
        var shared = S("Record", lib, "bbbbbbbbbbbbbbbb", (Guid?)null, true);
        Ok("a level that falls back to the text tile shares its file (same bytes, same hash)", (string)Get(shared, "Hash") == (string)Get(text, "Hash"));
        File.WriteAllBytes(levelText, new byte[] { 8 });
        S("Record", lib, "bbbbbbbbbbbbbbbb", (Guid?)Guid.NewGuid(), false);
        Ok("that level getting a picture keeps the text tile's file (still used)", File.Exists((string)S("FileOf", text)));
        S("Forget", lib);
        Ok("forgetting a library drops its entries", S("Find", lib, "aaaaaaaaaaaaaaaa") == null && S("FindByHash", (string)Get(newer, "Hash")) == null);
        Ok("an unreadable index starts empty rather than failing", ((Func<bool>)(() =>
        {
            File.WriteAllText(Path.Combine(dir, "library-art-safe", "index.json"), "{ not json");
            var s3 = Activator.CreateInstance(storeType, Any, null, new object[] { dir, clock }, null);
            return storeType.GetMethods(Any).First(x => x.Name == "Find").Invoke(s3, new object[] { lib, "aaaaaaaaaaaaaaaa" }) == null;
        }))());
    }
}
finally
{
    try { Directory.Delete(dir, true); } catch { }
}

Console.WriteLine();
Console.WriteLine("── 5. Making pictures (SafeArtService, with fakes) ─────────────");
var work = Path.Combine(Path.GetTempPath(), "hs-libart-svc-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
try
{
    var clockNow = new DateTime(2026, 12, 14, 9, 0, 0, DateTimeKind.Utc);
    var bg = Path.Combine(work, "dark.png"); File.WriteAllBytes(bg, new byte[] { 0x10 });
    var poster1 = Path.Combine(work, "p1.jpg"); File.WriteAllBytes(poster1, new byte[] { 1 });
    var poster2 = Path.Combine(work, "p2.jpg"); File.WriteAllBytes(poster2, new byte[] { 2 });
    var fakeLib = new FakeLibrary();
    var maker = new FakeMaker();
    var never = new HashSet<Guid>();
    var svcStore = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtStore(work, () => clockNow);
    var svc = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtService(svcStore, fakeLib, maker, bg, () => never, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    var movies = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Movies", CollectionType = "movies" };
    var music = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Music", CollectionType = "music" };
    var lvl = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel { Key = "aaaaaaaaaaaaaaaa", MaxScore = 12, Representative = Guid.NewGuid() };
    fakeLib.Libs.AddRange(new[] { movies, music }); fakeLib.Lvls.Add(lvl);
    var t1 = Guid.NewGuid(); var t2 = Guid.NewGuid();
    fakeLib.Titles[movies.Id] = new List<(Guid, bool, bool, string)> { (t1, true, true, poster1), (t2, true, true, poster2) };

    var e1 = svc.Ensure(movies, lvl);
    Ok("a level's picture is drawn from the first rated title it may open, with the library's name",
        e1 != null && !e1.Text && e1.SourceId == t1 && maker.Calls.LastOrDefault() == (poster1, "Movies"), e1 == null ? "null" : e1.SourceId + " " + maker.Calls.LastOrDefault());
    var calls = maker.Calls.Count;
    Ok("asked again within 7 days: the same picture, not drawn again", svc.Ensure(movies, lvl)?.Hash == e1?.Hash && maker.Calls.Count == calls);
    fakeLib.Disqualified.Add(t1);
    var e2 = svc.Ensure(movies, lvl);
    Ok("its source title no longer qualifies: remade from another", e2 != null && e2.SourceId == t2 && e2.Hash != e1?.Hash, e2?.SourceId.ToString());
    clockNow = clockNow.AddDays(8);
    calls = maker.Calls.Count;
    var e3 = svc.Ensure(movies, lvl);
    Ok("older than 7 days: remade", e3 != null && maker.Calls.Count > calls && e3.CreatedUtc == clockNow);
    var em = svc.Ensure(music, lvl);
    Ok("music gets the text tile (owner, Q-B), drawn on the dark background with its name",
        em != null && em.Text && maker.Calls.Any(c => c == (bg, "Music")));
    Ok("playlists and boxsets libraries do too", Jellyfin.Plugin.Homestead.LibraryArt.SafeArtService.TextOnlyTypes.SetEquals(new[] { "music", "playlists", "boxsets" }));
    var empty = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Shows", CollectionType = "tvshows" };
    fakeLib.Libs.Add(empty);
    fakeLib.Titles[empty.Id] = new List<(Guid, bool, bool, string)> { (Guid.NewGuid(), false, true, poster1) };
    var es = svc.Ensure(empty, lvl);
    Ok("nothing qualifies (under 18, unrated only): the text tile", es != null && es.Text && es.SourceId == null);
    Ok("served from its hashed file", es != null && File.Exists(svcStore.FileOf(es)));
    var t3 = Guid.NewGuid();
    fakeLib.Titles[empty.Id].Add((t3, true, true, poster2));
    calls = maker.Calls.Count;
    Ok("a fresh text tile isn't retried on an ordinary request", svc.Ensure(empty, lvl)?.Text == true && maker.Calls.Count == calls);
    svc.Refresh(false, default, empty.Id, afterScan: true);
    Ok("after a scan, a text tile is retried, and a title that now qualifies is used", svcStore.Find(empty.Id, lvl.Key)?.SourceId == t3);
    calls = maker.Calls.Count;
    svc.Refresh(false, default, empty.Id, afterScan: true);
    Ok("after another scan, a fresh picture whose source still qualifies is kept (Q-C)", maker.Calls.Count == calls);
    never.Add(t3);
    Ok("a title the administrator rules out is replaced", svc.Ensure(empty, lvl)?.SourceId != t3);
    maker.Throw = true;
    var broken = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Films", CollectionType = "movies" };
    fakeLib.Libs.Add(broken);
    fakeLib.Titles[broken.Id] = new List<(Guid, bool, bool, string)> { (Guid.NewGuid(), true, true, poster1) };
    Ok("drawing fails: no picture (and nothing thrown)", svc.Ensure(broken, lvl) == null);
    maker.Throw = false;
    var other = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Docs", CollectionType = "movies" };
    fakeLib.Libs.Add(other);
    fakeLib.Titles[other.Id] = new List<(Guid, bool, bool, string)> { (Guid.NewGuid(), true, true, poster1) };
    var now1 = svc.Current(other, lvl);
    Ok("asked for a picture that doesn't exist yet: the text tile now (the picture is made in the background)", now1 != null && now1.Text, now1?.Level);
    // pictures for a library or level no longer in use go at the next refresh.
    var gone = movies.Id;
    fakeLib.Libs.Remove(movies);
    var oldLevel = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel { Key = "dddddddddddddddd", MaxScore = 15, Representative = Guid.NewGuid() };
    fakeLib.Lvls.Add(oldLevel);
    svc.Ensure(other, oldLevel);
    fakeLib.Lvls.Remove(oldLevel);
    svc.Refresh(false);
    Ok("a removed library's pictures are dropped at the next refresh", svcStore.All().All(e => e.LibraryId != gone));
    Ok("  and a level nobody is at any more", svcStore.All().All(e => e.Level != "dddddddddddddddd"));
    Ok("  libraries' text tiles stay", svcStore.Find(other.Id, "text") != null);
    maker.Supported = false;
    var none2 = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "X", CollectionType = "movies" };
    fakeLib.Libs.Add(none2);
    Ok("no collage support at all: no picture (today's blank tile)", svc.Ensure(none2, lvl) == null && svc.EnsureText(none2) == null);
}
finally
{
    System.Threading.Thread.Sleep(300);
    try { Directory.Delete(work, true); } catch { }
}

Console.WriteLine();
Console.WriteLine("── 6. The settings page's side (SafeArtAdmin) ──────────────────");
{
    Jellyfin.Database.Implementations.Entities.User U(string name, int? age, string[] blocked = null)
    {
        var u = new Jellyfin.Database.Implementations.Entities.User(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x");
        Jellyfin.Data.UserEntityExtensions.SetPermission(u, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableAllFolders, true);
        u.MaxParentalRatingScore = age;
        if (blocked != null) Jellyfin.Data.UserEntityExtensions.SetPreference(u, Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags, blocked);
        return u;
    }
    var accounts = new List<(Jellyfin.Database.Implementations.Entities.User, string)>
    {
        (U("kid1", 12), "Kids"), (U("kid2", 12), "Sam"), (U("teen", 15), "Teen"), (U("adult", null), "Alex"), (U("tags", null, new[] { "Gore" }), "Ruby"),
    };
    var summaries = Jellyfin.Plugin.Homestead.LibraryArt.SafeArtAdmin.LevelSummaries(accounts);
    Ok("one summary per level in use (12, 15, tags); the adult has none", summaries.Count == 3, summaries.Count.ToString());
    var twelve = summaries.FirstOrDefault(x => x.AgeLimit == 12);
    Ok("a level lists its accounts by profile name", twelve != null && twelve.Accounts.SequenceEqual(new[] { "Kids", "Sam" }), twelve == null ? "none" : string.Join(",", twelve.Accounts));
    Ok("its key is the one pictures are filed under", twelve?.Key == Jellyfin.Plugin.Homestead.LibraryArt.SafeArtLevels.KeyOf(accounts[0].Item1));
    var tagsLevel = summaries.FirstOrDefault(x => x.AgeLimit == null);
    Ok("a tags-only level says which tags", tagsLevel != null && tagsLevel.BlockedTags.SequenceEqual(new[] { "Gore" }));
    Ok("levels come in age order, tags-only last", summaries.Select(x => x.AgeLimit).SequenceEqual(new int?[] { 12, 15, null }));

    var skipped = new List<Guid>();
    var title = Guid.NewGuid();
    Ok("never use a title: added once", Jellyfin.Plugin.Homestead.LibraryArt.SafeArtAdmin.SetSkipped(skipped, title, true) && skipped.Count == 1
        && !Jellyfin.Plugin.Homestead.LibraryArt.SafeArtAdmin.SetSkipped(skipped, title, true) && skipped.Count == 1);
    Ok("use it again: removed", Jellyfin.Plugin.Homestead.LibraryArt.SafeArtAdmin.SetSkipped(skipped, title, false) && skipped.Count == 0);
    Ok("an empty id is refused", !Jellyfin.Plugin.Homestead.LibraryArt.SafeArtAdmin.SetSkipped(skipped, Guid.Empty, true) && skipped.Count == 0);

    var cfg = new PluginConfiguration();
    cfg.SafeLibraryArtSkippedTitles.Add(Guid.NewGuid());
    var snap = (PluginConfiguration)typeof(PluginConfiguration).GetMethod("SnapshotForReading", Any).Invoke(cfg, null);
    Ok("a settings snapshot has its own copy of the never-used list", snap.SafeLibraryArtSkippedTitles.Count == 1 && !ReferenceEquals(snap.SafeLibraryArtSkippedTitles, cfg.SafeLibraryArtSkippedTitles));
    var ctlSrc = File.ReadAllText(Path.Combine(RepoRootLA(), "Controllers", "ProfilesController.cs"));
    Ok("an imported settings file brings its never-used list", ctlSrc.Contains("TryProperty(root, \"SafeLibraryArtSkippedTitles\""));

    var work2 = Path.Combine(Path.GetTempPath(), "hs-libart-adm-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(work2);
    try
    {
        var bg2 = Path.Combine(work2, "dark.png"); File.WriteAllBytes(bg2, new byte[] { 0x10 });
        var pa = Path.Combine(work2, "a.jpg"); File.WriteAllBytes(pa, new byte[] { 1 });
        var pb = Path.Combine(work2, "b.jpg"); File.WriteAllBytes(pb, new byte[] { 2 });
        var lib2 = new FakeLibrary(); var maker2 = new FakeMaker(); var never2 = new HashSet<Guid>();
        var store2b = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtStore(work2);
        var svc2 = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtService(store2b, lib2, maker2, bg2, () => never2, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var films = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = Guid.NewGuid(), Name = "Films", CollectionType = "movies" };
        var l12 = new Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel { Key = "cccccccccccccccc", MaxScore = 12, Representative = Guid.NewGuid() };
        lib2.Libs.Add(films); lib2.Lvls.Add(l12);
        var ta = Guid.NewGuid(); var tb = Guid.NewGuid();
        lib2.Titles[films.Id] = new List<(Guid, bool, bool, string)> { (ta, true, true, pa), (tb, true, true, pb) };
        svc2.Ensure(films, l12);
        never2.Add(ta);
        var remade = svc2.RemakeFrom(ta);
        Ok("ruling a title out remakes the pictures made from it, at once", remade == 1 && store2b.Find(films.Id, l12.Key)?.SourceId == tb, remade.ToString());
        Ok("  and only those", svc2.RemakeFrom(Guid.NewGuid()) == 0);
        var before = store2b.Find(films.Id, l12.Key)?.Hash;
        var n = svc2.Refresh(true, default, films.Id);
        Ok("Regenerate (one library) remakes its pictures even when fresh", n == 1 && maker2.Calls.Count >= 3, n + " " + maker2.Calls.Count);
    }
    finally
    {
        System.Threading.Thread.Sleep(200);
        try { Directory.Delete(work2, true); } catch { }
    }
}

Console.WriteLine();
Console.WriteLine($"{pass} passed, {fails.Count} failed");
return fails.Count == 0 ? 0 : 1;

static string RepoRootLA()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("no repository root");
}

sealed class FakeLibrary : Jellyfin.Plugin.Homestead.LibraryArt.ISafeArtLibrary
{
    public List<Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary> Libs = new();
    public List<Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel> Lvls = new();
    public Dictionary<Guid, List<(Guid Id, bool Rated, bool Allowed, string Path)>> Titles = new();
    public HashSet<Guid> Disqualified = new();
    public IReadOnlyList<Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary> Libraries() => Libs;
    public IReadOnlyList<Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel> Levels() => Lvls;
    public IReadOnlyList<Jellyfin.Plugin.Homestead.LibraryArt.ArtCandidate> Candidates(Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary library, Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel level, ISet<Guid> neverUse, int limit)
        => (Titles.TryGetValue(library.Id, out var l) ? l : new()).Select(t => new Jellyfin.Plugin.Homestead.LibraryArt.ArtCandidate
        {
            Facts = new Jellyfin.Plugin.Homestead.LibraryArt.TitleFacts { Id = t.Id, Rated = t.Rated, Allowed = t.Allowed && !Disqualified.Contains(t.Id), HasPicture = true, NeverUse = neverUse.Contains(t.Id) },
            PicturePath = t.Path,
        }).ToList();
    public bool StillQualifies(Guid titleId, Jellyfin.Plugin.Homestead.LibraryArt.ArtLevel level, ISet<Guid> neverUse) => !Disqualified.Contains(titleId) && !neverUse.Contains(titleId);
}

sealed class FakeMaker : Jellyfin.Plugin.Homestead.LibraryArt.ICollageMaker
{
    public List<(string Input, string Name)> Calls = new();
    public bool Throw;
    public bool Supported { get; set; } = true;
    public void Make(IReadOnlyList<string> inputs, string outputPath, string name)
    {
        if (Throw) throw new InvalidOperationException("no");
        Calls.Add((inputs[0], name));
        File.WriteAllText(outputPath, inputs[0] + "|" + name + "|" + Calls.Count);
    }
}
