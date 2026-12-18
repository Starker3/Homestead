using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Xml.Serialization;
using Jellyfin.Plugin.Homestead;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// The starter avatars: Starkfin's nine built-in pictures every server offers until the
// administrator switches them off (asked for in issue #32).
//
// The avatar library starts empty, and on a television an empty library is the
// whole picker — there is no file browser to upload from. So the set has to be
// there on a fresh install with nothing configured, has to be really inside the
// plugin (the release zip holds one DLL and nothing else), and has to go away
// completely when switched off: not listed, not served, not copyable.
//
// Everything new is reached by reflection, so pointed at a build without the
// feature this runs and fails rather than refusing to compile.
// ─────────────────────────────────────────────────────────────────────────────

static string RepoRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj")))
        d = d.Parent;
    if (d == null) throw new InvalidOperationException("Could not find the repository root.");
    return d.FullName;
}

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name); }
}

const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance
                       | BindingFlags.NonPublic | BindingFlags.Public;

var asm = typeof(PluginConfiguration).Assembly;
var starterType = asm.GetType("Jellyfin.Plugin.Homestead.Configuration.StarterAvatars");
var folder = Path.Combine(RepoRoot(), "Web", "starter-avatars");

Console.WriteLine();
Console.WriteLine("── The set is inside the plugin ────────────────────────────────");

Ok("there is a starter set", starterType != null);

var catalogue = new List<(string Slug, string DisplayName)>();
if (starterType != null)
{
    var all = starterType.GetField("All", Any)?.GetValue(null) as System.Collections.IEnumerable;
    foreach (var entry in all ?? Array.Empty<object>())
    {
        var t = entry.GetType();
        catalogue.Add(((string)t.GetField("Item1").GetValue(entry), (string)t.GetField("Item2").GetValue(entry)));
    }
}

Ok("Starkfin's 48, and the retired sunrise (" + catalogue.Count + ")", catalogue.Count == 49);
Ok("no slug twice", catalogue.Select(c => c.Slug).Distinct(StringComparer.OrdinalIgnoreCase).Count() == catalogue.Count);
Ok("no name twice, since the name is the tooltip and the screen-reader label",
   catalogue.Select(c => c.DisplayName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == catalogue.Count);
Ok("slugs are plain lower-case words, safe in a URL and a file name",
   catalogue.Count > 0 && catalogue.All(c => System.Text.RegularExpressions.Regex.IsMatch(c.Slug, "^[a-z]+(-[a-z]+)*$")));

Console.WriteLine();
Console.WriteLine("── 1.1.18: each cartoon's own colour ───────────────────────────");
// A profile that takes a cartoon takes its colour as its avatar colour, as the apps do
// (Starkfin-other's CARTOON_COLORS), so the web needs no colour picker.
var colorFor = starterType?.GetMethod("ColorFor", Any);
Ok("StarterAvatars.ColorFor exists", colorFor != null);
string ColorOf(string slug) => colorFor == null ? null : (string)colorFor.Invoke(null, new object[] { slug });
Ok("every catalogue slug has a colour", catalogue.Count > 0 && catalogue.All(c => ColorOf(c.Slug) != null));
Ok("each is #RRGGBB", catalogue.All(c => ColorOf(c.Slug) is string v && System.Text.RegularExpressions.Regex.IsMatch(v, "^#[0-9A-F]{6}$")));
// Lead's ruling (12 Dec): each PNG's own background pixel, for all 49, the first nine included.
Ok("the first nine are their PNG's own background too (fox #FFDEAA, bear #BEE1F5, owl #3C4678, penguin #AFD7FF)",
   ColorOf("fox") == "#FFDEAA" && ColorOf("bear") == "#BEE1F5" && ColorOf("owl") == "#3C4678" && ColorOf("penguin") == "#AFD7FF");
Ok("as are the rest (hedgehog #E4D6F5, ghost #6E55AA, crystal #285270, snowman's sky #2D6E96, the retired sunrise #FFAA78)",
   ColorOf("hedgehog") == "#E4D6F5" && ColorOf("ghost") == "#6E55AA" && ColorOf("crystal") == "#285270"
   && ColorOf("snowman") == "#2D6E96" && ColorOf("sunrise") == "#FFAA78");
Ok("any case finds it; an unknown slug has none", ColorOf("HEDGEHOG") == "#E4D6F5" && ColorOf("nope") == null);
var controllerSrc = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
Ok("the avatar list sends it with each built-in avatar", controllerSrc.Contains("Color = StarterAvatars.ColorFor(s.Slug)"));
// Review of 1.1.18: the Settings menu's picker (me/picture) saved the cartoon but not its colour.
var colorForId = starterType?.GetMethod("ColorForId", Any);
Ok("StarterAvatars.ColorForId exists", colorForId != null);
string ColorOfId(string id) => colorForId == null ? null : (string)colorForId.Invoke(null, new object[] { id });
Ok("a built-in avatar's id gives its colour", ColorOfId("starter-ghost") == "#6E55AA" && ColorOfId("STARTER-Hedgehog") == "#E4D6F5");
Ok("anything else gives none (a bare slug, an administrator's picture, nothing)",
   ColorOfId("ghost") == null && ColorOfId("9f2c41a0b7d3") == null && ColorOfId(null) == null && ColorOfId("starter-nope") == null);
var ownAt = controllerSrc.IndexOf("[HttpPost(\"me/picture\")]", StringComparison.Ordinal);
var ownEnd = ownAt < 0 ? -1 : controllerSrc.IndexOf("return Ok(new OwnPictureAnswer", ownAt, StringComparison.Ordinal);
var ownBody = ownAt < 0 || ownEnd < 0 ? "" : controllerSrc.Substring(ownAt, ownEnd - ownAt);
Ok("me/picture gives the profile its cartoon's colour (by its bytes since the lead's ruling; tests/cs/cartooncolors)",
   ownBody.Contains("CartoonColorOf(callerId)") && ownBody.Contains("row.AvatarColor = cartoonColor"));

// The release zip holds Jellyfin.Plugin.Homestead.dll and nothing else, so a picture that is a
// file in the repository but not a resource in the assembly does not exist for users.
var resources = new HashSet<string>(asm.GetManifestResourceNames());
var notEmbedded = new List<string>();
var notPng = new List<string>();
var wrongSize = new List<string>();
foreach (var (slug, _) in catalogue)
{
    using var s = asm.GetManifestResourceStream("Jellyfin.Plugin.Homestead.StarterAvatars." + slug + ".png");
    if (s == null) { notEmbedded.Add(slug); continue; }
    var head = new byte[24];
    var read = s.Read(head, 0, head.Length);
    bool png = read == 24 && head[0] == 0x89 && head[1] == 'P' && head[2] == 'N' && head[3] == 'G'
            && head[12] == 'I' && head[13] == 'H' && head[14] == 'D' && head[15] == 'R';
    if (!png) { notPng.Add(slug); continue; }
    int w = head[16] << 24 | head[17] << 16 | head[18] << 8 | head[19];
    int h = head[20] << 24 | head[21] << 16 | head[22] << 8 | head[23];
    if (w != 512 || h != 512) wrongSize.Add(slug + " " + w + "x" + h);
}
Ok("every picture is embedded in the assembly", catalogue.Count > 0 && notEmbedded.Count == 0);
foreach (var n in notEmbedded) Console.WriteLine("        not embedded: " + n);
Ok("and is a PNG", catalogue.Count > 0 && notPng.Count == 0);
foreach (var n in notPng) Console.WriteLine("        not a PNG: " + n);
Ok("512 square, as the apps draw them", catalogue.Count > 0 && wrongSize.Count == 0);
foreach (var n in wrongSize) Console.WriteLine("        " + n);

var onDisk = Directory.Exists(folder)
    ? Directory.GetFiles(folder, "*.png").Select(f => Path.GetFileNameWithoutExtension(f)).ToList()
    : new List<string>();
var orphans = onDisk.Where(f => !catalogue.Any(c => c.Slug == f)).ToList();
Ok("no picture in Web/starter-avatars that the catalogue does not list", onDisk.Count > 0 && orphans.Count == 0);
foreach (var o in orphans) Console.WriteLine("        unlisted: " + o);

// Starkfin artwork, not open licensed: the notice is ARTWORK.md at the root, and no
// other licence file sits beside the pictures any more.
Ok("ARTWORK.md says whose they are",
   File.Exists(Path.Combine(RepoRoot(), "ARTWORK.md"))
   && File.ReadAllText(Path.Combine(RepoRoot(), "ARTWORK.md")).Contains("Copyright (c) 2026 Starker3. All rights reserved."));
Ok("and the old Fluent Emoji licence is gone", !File.Exists(Path.Combine(folder, "LICENSE.txt"))
   && asm.GetManifestResourceStream("Jellyfin.Plugin.Homestead.StarterAvatars.LICENSE.txt") == null);

Console.WriteLine();
Console.WriteLine("── On by default, including for an existing server ─────────────");

var enabledProp = typeof(PluginConfiguration).GetProperty("EnableStarterAvatars");
Ok("there is a setting", enabledProp != null && enabledProp.PropertyType == typeof(bool));
if (enabledProp != null)
{
    Ok("a new configuration has it on", (bool)enabledProp.GetValue(new PluginConfiguration()));

    // What an upgrade looks like: Jellyfin reads the saved XML with XmlSerializer, and a
    // server that saved its settings before this existed has no element for it.
    var xs = new XmlSerializer(typeof(PluginConfiguration));
    var old = "<?xml version=\"1.0\"?><PluginConfiguration xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">"
            + "<MaxProfilesPerUser>4</MaxProfilesPerUser><DisallowCustomAvatarUploads>true</DisallowCustomAvatarUploads>"
            + "</PluginConfiguration>";
    var upgraded = (PluginConfiguration)xs.Deserialize(new StringReader(old));
    Ok("an existing server's saved settings come up with it on", (bool)enabledProp.GetValue(upgraded));

    var off = old.Replace("</PluginConfiguration>", "<EnableStarterAvatars>false</EnableStarterAvatars></PluginConfiguration>");
    Ok("and switched off stays off across a restart",
       !(bool)enabledProp.GetValue((PluginConfiguration)xs.Deserialize(new StringReader(off))));
}

Console.WriteLine();
Console.WriteLine("── What users are offered, and what the switch takes away ──────");

var tempDir = Path.Combine(Path.GetTempPath(), "homestead-starter-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tempDir);
try
{
    var plugin = (Plugin)Activator.CreateInstance(typeof(Plugin), new StubPaths(tempDir), new StubXml());
    var config = plugin.Configuration;

    // One avatar the administrator uploaded, with its file where the library keeps them.
    var libraryFolder = Path.Combine(tempDir, "plugins", "Homestead", "avatars");
    Directory.CreateDirectory(libraryFolder);
    File.WriteAllBytes(Path.Combine(libraryFolder, "a1b2c3d4e5f6.png"), new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 1 });
    config.AvatarLibrary.Add(new AvatarLibraryItem { Id = "a1b2c3d4e5f6", DisplayName = "Grandma", Extension = ".png" });

    var adminId = Guid.NewGuid();
    var controller = MakeController(adminId, UserManagerStub.Create(adminId, new UserDto { Policy = new UserPolicy { IsAdministrator = true } }));

    List<JsonElement> Listed()
    {
        var res = controller.GetAvatarLibrary();
        var value = (res.Result as OkObjectResult)?.Value ?? res.Value;
        var json = JsonSerializer.SerializeToElement(value);
        return json.GetProperty("Avatars").EnumerateArray().ToList();
    }
    bool IsStarter(JsonElement a) => a.TryGetProperty("IsStarter", out var v) && v.ValueKind == JsonValueKind.True;

    var on = Listed();
    var starters = on.Where(IsStarter).ToList();
    Ok("a fresh server offers the 48: sunrise is served but no longer offered (" + starters.Count + ")", starters.Count == 48 && !starters.Any(a => a.GetProperty("Id").GetString() == "starter-sunrise"));
    Ok("sunrise is still served, so a profile that has it keeps it", controller.GetLibraryAvatar("starter-sunrise") is FileStreamResult);
    Ok("after the administrator's own, which are listed first",
       on.Count == 49 && on[0].GetProperty("Id").GetString() == "a1b2c3d4e5f6" && !IsStarter(on[0]));
    Ok("each with an id that cannot collide with an uploaded one",
       starters.Count > 0 && starters.All(a => a.GetProperty("Id").GetString().StartsWith("starter-")));
    Ok("in the catalogue's order",
       starters.Select(a => a.GetProperty("Id").GetString()).SequenceEqual(catalogue.Where(c => c.Slug != "sunrise").Select(c => "starter-" + c.Slug)));

    // Served: the picker draws every thumbnail as an <img>.
    var fox = controller.GetLibraryAvatar("starter-fox") as FileStreamResult;
    Ok("a starter picture is served", fox != null);
    if (fox != null)
    {
        Ok("as image/png", fox.ContentType == "image/png");
        using var ms = new MemoryStream();
        fox.FileStream.CopyTo(ms);
        Ok("byte for byte the file in the repository",
           ms.ToArray().SequenceEqual(File.ReadAllBytes(Path.Combine(folder, "fox.png"))));
        Ok("with a cache validator, so the picker does not refetch them every time",
           fox.EntityTag != null && !fox.EntityTag.IsWeak);
        var cc = controller.Response.Headers["Cache-Control"].ToString();
        Ok("cached the same way as every other avatar (" + cc + ")", cc.Contains("private") && cc.Contains("max-age=3600"));
    }
    Ok("the id is matched case-blind, as uploaded ones are",
       controller.GetLibraryAvatar("STARTER-Fox") is FileStreamResult);
    Ok("an id that is not in the catalogue is a 404",
       controller.GetLibraryAvatar("starter-velociraptor") is NotFoundResult);
    Ok("and so is one that tries to walk out of it",
       controller.GetLibraryAvatar("starter-../../LICENSE") is NotFoundResult
       && controller.GetLibraryAvatar("starter-") is NotFoundResult);

    // Chosen: on a server limited to the library, a choice is copied server-side by id.
    var copy = typeof(ProfilesBaseController).GetMethod("CopyLibraryAvatar", Any);
    var profileFolder = Path.Combine(tempDir, "profiles");
    Directory.CreateDirectory(profileFolder);
    var profileId = Guid.NewGuid().ToString();
    File.WriteAllBytes(Path.Combine(profileFolder, profileId + ".jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 1 });
    var copied = copy != null && (bool)copy.Invoke(controller, new object[] { "starter-owl", profileFolder, profileId });
    Ok("choosing one copies it to the profile", copied);
    Ok("as the profile's own file, byte for byte",
       File.Exists(Path.Combine(profileFolder, profileId + ".png"))
       && File.ReadAllBytes(Path.Combine(profileFolder, profileId + ".png"))
              .SequenceEqual(File.ReadAllBytes(Path.Combine(folder, "owl.png"))));
    Ok("replacing the picture it had, not sitting beside it",
       !File.Exists(Path.Combine(profileFolder, profileId + ".jpg")));
    var find = typeof(ProfilesBaseController).GetMethod("FindImageFile", Any);
    var found = find?.Invoke(null, new object[] { profileFolder, profileId, true });
    Ok("and the profile's thumbnail request finds it (there is one size, and it is thumbnail-sized)",
       found != null && found.ToString().Contains(".png") && found.ToString().Contains("image/png"));

    // Switched off, through the endpoint the settings page uses.
    var settingsType = asm.GetType("Jellyfin.Plugin.Homestead.Models.AdminSettingsRequest", true);
    var settings = Activator.CreateInstance(settingsType);
    var settingsProp = settingsType.GetProperty("EnableStarterAvatars");
    Ok("the settings page can send the switch", settingsProp != null);
    settingsProp?.SetValue(settings, (bool?)false);
    var saved = typeof(ProfilesController).GetMethod("UpdateAdminSettings").Invoke(controller, new[] { settings });
    Ok("an administrator can switch them off (" + saved?.GetType().Name + ")", saved is OkResult || saved is OkObjectResult);
    Ok("which saves", enabledProp != null && !(bool)enabledProp.GetValue(config));

    var off2 = Listed();
    Ok("switched off, none are listed", off2.Count(IsStarter) == 0);
    Ok("and the administrator's own still are", off2.Count == 1);
    Ok("none are served", controller.GetLibraryAvatar("starter-fox") is NotFoundResult);
    // Whatever the profile has now — the owl, if the copy above worked — must survive.
    var current = Directory.GetFiles(profileFolder, profileId + ".*").FirstOrDefault();
    var before = current != null ? File.ReadAllBytes(current) : null;
    var copiedOff = copy != null && (bool)copy.Invoke(controller, new object[] { "starter-fox", profileFolder, profileId });
    Ok("none can be chosen by id", !copiedOff);
    Ok("and a refused choice leaves the profile's current picture alone",
       current != null && File.Exists(current) && File.ReadAllBytes(current).SequenceEqual(before));

    // 1.1.19: the duplicate POST admin/avatars/settings is gone; admin/settings carries it.
    Ok("the duplicate avatar-settings route is gone",
       typeof(ProfilesController).GetMethod("UpdateAvatarSettings") == null && asm.GetType("Jellyfin.Plugin.Homestead.Models.AvatarSettingsRequest") == null);
    var backOn = Activator.CreateInstance(settingsType);
    settingsProp?.SetValue(backOn, (bool?)true);
    typeof(ProfilesController).GetMethod("UpdateAdminSettings").Invoke(controller, new[] { backOn });
    Ok("and the settings page's own save switches them back on",
       enabledProp != null && (bool)enabledProp.GetValue(config) && Listed().Count(IsStarter) == 48);

    // Not an administrator: the switch is refused, the setting untouched.
    var userId = Guid.NewGuid();
    var userController = MakeController(userId, UserManagerStub.Create(userId, new UserDto { Policy = new UserPolicy { IsAdministrator = false } }));
    var denied = Activator.CreateInstance(settingsType);
    settingsProp?.SetValue(denied, (bool?)false);
    var refused = typeof(ProfilesController).GetMethod("UpdateAdminSettings").Invoke(userController, new[] { denied });
    Ok("someone who is not an administrator cannot switch them off",
       refused is ObjectResult { StatusCode: 403 });  // 1.1.10: 403, not 401
    Ok("and the setting is untouched", enabledProp != null && (bool)enabledProp.GetValue(config));
}
finally
{
    try { Directory.Delete(tempDir, true); } catch { }
}

Console.WriteLine();
if (fails.Count > 0)
{
    Console.WriteLine("  Failures:");
    foreach (var f in fails) Console.WriteLine("   - " + f);
    Console.WriteLine(pass + " passed, " + fails.Count + " failed");
    return 1;
}
Console.WriteLine(pass + " passed, 0 failed");
return 0;

// Built without its constructor: the real one wants Jellyfin's whole DI graph, and none
// of it is reached by these endpoints apart from the user manager, which is stubbed.
static ProfilesController MakeController(Guid userId, IUserManager users)
{
#pragma warning disable SYSLIB0050
    var c = (ProfilesController)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(ProfilesController));
#pragma warning restore SYSLIB0050
    typeof(ProfilesBaseController).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(c, NullLogger.Instance);
    typeof(ProfilesBaseController).GetField("_userManager", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(c, users);
    var http = new DefaultHttpContext();
    http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", userId.ToString()) }, "test"));
    c.ControllerContext = new ControllerContext { HttpContext = http };
    return c;
}

sealed class StubPaths : MediaBrowser.Common.Configuration.IApplicationPaths
{
    private readonly string _root;
    public StubPaths(string root) { _root = root; }
    public string ProgramDataPath => _root;
    public string WebPath => _root;
    public string ProgramSystemPath => _root;
    public string DataPath => _root;
    public string ImageCachePath => _root;
    public string PluginsPath => _root;
    public string PluginConfigurationsPath => _root;
    public string LogDirectoryPath => _root;
    public string ConfigurationDirectoryPath => _root;
    public string SystemConfigurationFilePath => Path.Combine(_root, "system.xml");
    public string CachePath { get => _root; set { } }
    public string TempDirectory => _root;
    public string VirtualDataPath => _root;
    public string TrickplayPath => _root;
    public string BackupPath => _root;
    public void MakeSanityCheckOrThrow() { }
    public void CreateAndCheckMarker(string path, string markerName, bool recursive = false) { }
}

// Never reads, never writes: the configuration is built fresh and saves are no-ops.
sealed class StubXml : MediaBrowser.Model.Serialization.IXmlSerializer
{
    public void SerializeToStream(object obj, Stream stream) { }
    public void SerializeToFile(object obj, string file) { }
    public object DeserializeFromFile(Type type, string file) => throw new FileNotFoundException("stub serializer", file);
    public object DeserializeFromStream(Type type, Stream stream) => throw new NotSupportedException();
    public object DeserializeFromBytes(Type type, byte[] buffer) => throw new NotSupportedException();
}

public class UserManagerStub : DispatchProxy
{
    private Guid _id;
    private UserDto _dto;

    public static IUserManager Create(Guid id, UserDto dto)
    {
        var proxy = Create<IUserManager, UserManagerStub>();
        var stub = (UserManagerStub)(object)proxy;
        stub._id = id;
        stub._dto = dto;
        return proxy;
    }

    protected override object Invoke(MethodInfo targetMethod, object[] args)
    {
        switch (targetMethod.Name)
        {
            case "GetUserById":
                return (Guid)args[0] == _id
                    ? System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                        typeof(Jellyfin.Database.Implementations.Entities.User))
                    : null;
            case "GetUserDto":
                return _dto;
            default:
                throw new NotSupportedException("IUserManager." + targetMethod.Name + " is not modelled here");
        }
    }
}
