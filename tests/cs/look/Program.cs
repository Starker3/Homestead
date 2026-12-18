using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Serialization;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Homestead;
using Jellyfin.Plugin.Homestead.Configuration;
using Jellyfin.Plugin.Homestead.Controllers;
using Jellyfin.Plugin.Homestead.Models;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

// ─────────────────────────────────────────────────────────────────────────────
// The Starkfin look, server half, against the compiled plugin.
//
// The nine Homestead themes are gone. Homestead's screens follow Jellyfin's own theme,
// and one administrator switch, AlwaysStarkfinLook (off by default), puts every viewer on
// the Starkfin look instead.
//
//   - a configuration saved by 1.0.5, with DefaultTheme, AllowProfileThemes and a Theme on
//     each profile row, still loads, through the same code Jellyfin runs, with nothing
//     else lost and the new switch off;
//   - the switch round-trips, and a file without it reads as off;
//   - the theme settings, the Themes type and the /theme route are really gone;
//   - JSON from an older page that still sends theme fields is still accepted;
//   - GET /preferences carries the switch, POST /admin/settings sets it.
//
// The first one is the one that would hurt. When Jellyfin's BasePlugin<T> cannot read the
// file it creates a default configuration and saves it over the file (Configuration/Plugin.cs
// keeps a last good copy for that day), so an upgrade that made old files unreadable would
// cost every household. Jellyfin 12.4's MyXmlSerializer is plain
// new XmlSerializer(type).Deserialize(XmlReader.Create(stream)) with no UnknownElement
// handler, so elements with no property are skipped. JellyfinXml below is that class.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  — " + detail)); }
}

const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

string NewDir()
{
    var d = Path.Combine(Path.GetTempPath(), "homestead-look-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(d);
    return d;
}
var dirs = new List<string>();

var ALEX = Guid.NewGuid();
var RUBY = Guid.NewGuid();
var KIDS = Guid.NewGuid();
var LIBRARY = Guid.NewGuid();

Console.WriteLine();
Console.WriteLine("── A configuration saved by 1.0.5 ──────────────────────────────");

// Every setting away from its default, so a reset to defaults cannot pass for a load.
var before = new PluginConfiguration
{
    MaxProfilesPerUser = 3,
    AllowLanPinBypass = true,
    DisallowCustomAvatarUploads = true,
    EnableStarterAvatars = false,
    ProfileImageQuality = ImageQualities.High,
    DefaultAskOnStartup = false,
    PanicCodeHash = "panic-hash",
};
before.Mappings.Add(new ProfileMapping
{
    ProfileUserId = ALEX, MasterUserId = ALEX, ProfileName = "Alex", PinHash = "alex-pin-hash",
    AvatarColor = "#112233", AskOnStartup = true, LockoutMinutes = 10
});
before.Mappings.Add(new ProfileMapping
{
    ProfileUserId = RUBY, MasterUserId = ALEX, ProfileName = "Ruby", PinHash = "ruby-pin-hash",
    AvatarColor = "#AA0000", TransparentAvatar = true, BypassPinOnLocalNetwork = true,
    EnabledFolders = new List<Guid> { LIBRARY }, BlockedTags = new List<string> { "scary" },
    LockoutMinutes = 0
});
before.Mappings.Add(new ProfileMapping { ProfileUserId = KIDS, MasterUserId = ALEX, ProfileName = "Kids" });

// Saved the way Jellyfin saves, then turned into what 1.0.5 wrote: DefaultTheme and
// AllowProfileThemes where AlwaysStarkfinLook now sits (after DefaultAskOnStartup since 1.1.19),
// and Theme as the last element of a profile row. Kids never chose, so 1.0.5 wrote no
// Theme for it (XmlSerializer leaves out a null string).
var xml = new JellyfinXml();
string saved;
using (var ms = new MemoryStream())
{
    xml.SerializeToStream(before, ms);
    saved = System.Text.Encoding.UTF8.GetString(ms.ToArray());
}
var doc = XDocument.Parse(saved);
var look = doc.Root.Element("AlwaysStarkfinLook");
Ok("a current save writes the switch, where the theme settings used to be",
   look != null && (look.ElementsBeforeSelf().LastOrDefault()?.Name.LocalName == "DefaultAskOnStartup"));
look?.ReplaceWith(new XElement("DefaultTheme", "crimson"), new XElement("AllowProfileThemes", "false"));
var rows = doc.Root.Element("Mappings").Elements("ProfileMapping").ToList();
rows[0].Add(new XElement("Theme", "nightfall"));
rows[1].Add(new XElement("Theme", "glass"));
// 1.1.5: three link settings a profile row carried until 1.1.4, read and written by nothing.
rows[0].Add(new XElement("AllowHouseholdLanBypass", "true"), new XElement("HideMySubProfilesFromOthers", "true"), new XElement("HideOthersSubProfilesFromMe", "false"));
// 1.1.19: IsHidden, written by every release before and read by nothing.
rows[0].Add(new XElement("IsHidden", "false"));
rows[1].Add(new XElement("IsHidden", "true"));
Ok("1.1.19: a profile row has no IsHidden any more", typeof(ProfileMapping).GetProperty("IsHidden") == null);
Ok("1.1.19: there is no switch for the household PIN on Add profile (always asked)", typeof(PluginConfiguration).GetProperty("RequireMasterPinForCreation") == null);
doc.Root.Add(new XElement("RequireMasterPinForCreation", "false"));
Ok("1.1.19: there is no injection method to choose (always served live)", typeof(PluginConfiguration).GetProperty("IndexInjectionMode") == null);
Ok("1.1.19: no device list and no per-profile allowlist", typeof(PluginConfiguration).GetProperty("KnownDevices") == null
   && typeof(ProfileMapping).GetProperty("AllowedDeviceIds") == null);
rows[1].Add(new XElement("AllowedDeviceIds", new XElement("string", "atv-1")));
doc.Root.Add(new XElement("KnownDevices", new XElement("KnownDevice", new XElement("DeviceId", "atv-1"), new XElement("DeviceName", "Den TV"))));
doc.Root.Add(new XElement("IndexInjectionMode", "both"));
// 1.1.19 (owner, 13 Dec): per-profile library artwork is removed; a row that has some still loads.
Ok("1.1.19: a profile row has no library artwork any more", typeof(ProfileMapping).GetProperty("LibraryArtwork") == null
   && typeof(PluginConfiguration).Assembly.GetType("Jellyfin.Plugin.Homestead.Configuration.LibraryArtwork") == null
   && typeof(PluginConfiguration).Assembly.GetType("Jellyfin.Plugin.Homestead.Configuration.LibraryArtworkModes") == null);
rows[1].Add(new XElement("LibraryArtwork",
    new XElement("LibraryArtwork", new XElement("LibraryId", LIBRARY), new XElement("Mode", "custom")),
    new XElement("LibraryArtwork", new XElement("LibraryId", Guid.NewGuid()), new XElement("Mode", "none"))));
// An old household-link group, as an older version wrote them.
doc.Root.Add(new XElement("HomesteadGroups", new XElement("HomesteadGroup",
    new XElement("GroupId", "g1"), new XElement("HomesteadCode", "ABC123"), new XElement("OwnerUserId", ALEX),
    new XElement("MemberUserIds", new XElement("guid", Guid.NewGuid())))));
var oldXml = doc.Declaration + Environment.NewLine + doc.ToString();
Ok("the old file has DefaultTheme=crimson and AllowProfileThemes=false",
   oldXml.Contains("<DefaultTheme>crimson</DefaultTheme>") && oldXml.Contains("<AllowProfileThemes>false</AllowProfileThemes>"));
Ok("two rows with a Theme, and no AlwaysStarkfinLook",
   doc.Descendants("Theme").Count() == 2 && !oldXml.Contains("AlwaysStarkfinLook"));

void CheckLoaded(string how, PluginConfiguration c)
{
    Ok(how + ": the settings are kept",
       c.MaxProfilesPerUser == 3 && c.AllowLanPinBypass
       && c.DisallowCustomAvatarUploads && !c.EnableStarterAvatars && c.ProfileImageQuality == ImageQualities.High
       && !c.DefaultAskOnStartup
       && c.PanicCodeHash == "panic-hash");
    Ok(how + ": the three profiles, in order, with their ids and names",
       c.Mappings.Count == 3
       && c.Mappings.Select(m => m.ProfileUserId).SequenceEqual(new[] { ALEX, RUBY, KIDS })
       && c.Mappings.All(m => m.MasterUserId == ALEX)
       && c.Mappings.Select(m => m.ProfileName).SequenceEqual(new[] { "Alex", "Ruby", "Kids" }));
    var alex = c.Mappings.FirstOrDefault(m => m.ProfileUserId == ALEX);
    var ruby = c.Mappings.FirstOrDefault(m => m.ProfileUserId == RUBY);
    Ok(how + ": PIN hashes, colours, the startup prompt and lock times are kept",
       alex?.PinHash == "alex-pin-hash" && ruby?.PinHash == "ruby-pin-hash"
       && alex.AvatarColor == "#112233" && ruby.AvatarColor == "#AA0000"
       && alex.AskOnStartup == true
       && alex.LockoutMinutes == 10 && ruby.LockoutMinutes == 0);
    Ok(how + ": libraries, tags and the LAN bypass are kept",
       ruby != null && ruby.TransparentAvatar && ruby.BypassPinOnLocalNetwork
       && ruby.EnabledFolders?.SequenceEqual(new[] { LIBRARY }) == true
       && ruby.BlockedTags?.SequenceEqual(new[] { "scary" }) == true);
    Ok(how + ": the Starkfin look is off", !c.AlwaysStarkfinLook);
}

// 1. Exactly Jellyfin's read: XmlSerializer over XmlReader.Create(stream).
PluginConfiguration direct = null;
Exception thrown = null;
try
{
    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(oldXml));
    using var reader = XmlReader.Create(stream);
    direct = (PluginConfiguration)new XmlSerializer(typeof(PluginConfiguration)).Deserialize(reader);
}
catch (Exception e) { thrown = e; }
Ok("XmlSerializer over XmlReader.Create reads it without throwing", thrown == null && direct != null, thrown?.Message);
if (direct != null) CheckLoaded("read directly", direct);

// 2. And through the real Plugin and Jellyfin's real BasePlugin<T>.LoadConfiguration, whose
// catch is the one that would reset everything.
var upgradeDir = NewDir();
dirs.Add(upgradeDir);
var probe = new Plugin(new StubPaths(upgradeDir), new JellyfinXml());
var configPath = probe.ConfigurationFilePath;
File.WriteAllText(configPath, oldXml);
var upgradedPlugin = new Plugin(new StubPaths(upgradeDir), new JellyfinXml());
var upgraded = upgradedPlugin.Configuration;
CheckLoaded("loaded by the plugin", upgraded);
Ok("the file was read, not replaced: it is byte for byte what was written",
   File.ReadAllText(configPath) == oldXml);
Ok("and nothing was set aside as unreadable", Directory.GetFiles(upgradeDir, "*.unreadable-*").Length == 0);

// The next save drops the old elements and writes the switch.
upgradedPlugin.SaveConfiguration();
var resaved = File.ReadAllText(configPath);
Ok("saved again, the theme elements are gone and the switch is written",
   !resaved.Contains("Theme>") && resaved.Contains("<AlwaysStarkfinLook>false</AlwaysStarkfinLook>"));
Ok("  and the Homestead groups removed in 1.1.6", oldXml.Contains("<HomesteadGroups>") && !resaved.Contains("HomesteadGroup"));
Ok("  and so are the link settings removed in 1.1.5 (the old file with them loaded)",
   oldXml.Contains("<AllowHouseholdLanBypass>true</AllowHouseholdLanBypass>") && !resaved.Contains("AllowHouseholdLanBypass")
   && !resaved.Contains("HideMySubProfilesFromOthers") && !resaved.Contains("HideOthersSubProfilesFromMe"));

Console.WriteLine();
Console.WriteLine("── The switch ──────────────────────────────────────────────────");

var serializer = new XmlSerializer(typeof(PluginConfiguration));
PluginConfiguration Read(string text)
{
    using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
    using var reader = XmlReader.Create(stream);
    return (PluginConfiguration)serializer.Deserialize(reader);
}
string Write(PluginConfiguration c)
{
    using var ms = new MemoryStream();
    xml.SerializeToStream(c, ms);
    return System.Text.Encoding.UTF8.GetString(ms.ToArray());
}

Ok("a new configuration has it off", !new PluginConfiguration().AlwaysStarkfinLook);
Ok("a file without the element reads as off",
   !Read("<?xml version=\"1.0\"?><PluginConfiguration><MaxProfilesPerUser>4</MaxProfilesPerUser></PluginConfiguration>").AlwaysStarkfinLook);
var on = Write(new PluginConfiguration { AlwaysStarkfinLook = true });
Ok("on is saved", on.Contains("<AlwaysStarkfinLook>true</AlwaysStarkfinLook>"));
Ok("and read back on", Read(on).AlwaysStarkfinLook);
Ok("and kept by the locked read copy", Read(on).SnapshotForReading().AlwaysStarkfinLook);
Ok("off is saved and read back off", !Read(Write(new PluginConfiguration())).AlwaysStarkfinLook);

Console.WriteLine();
Console.WriteLine("── The themes are gone ─────────────────────────────────────────");

var asm = typeof(PluginConfiguration).Assembly;
string[] removed = { "DefaultTheme", "AllowProfileThemes" };
Ok("PluginConfiguration has no DefaultTheme or AllowProfileThemes",
   removed.All(n => typeof(PluginConfiguration).GetProperty(n, Any) == null));
Ok("ProfileMapping has no Theme", typeof(ProfileMapping).GetProperty("Theme", Any) == null);
var themeTypes = asm.GetTypes().Where(t => t.Name.Contains("Theme", StringComparison.OrdinalIgnoreCase)).Select(t => t.FullName).ToList();
Ok("the plugin has no Themes, ThemeChange or SetProfileThemeRequest type",
   themeTypes.Count == 0, string.Join(", ", themeTypes));
Ok("the create and update requests have no Theme",
   typeof(CreateProfileRequest).GetProperty("Theme") == null && typeof(UpdateProfileRequest).GetProperty("Theme") == null);
Ok("the admin settings request has no DefaultTheme or AllowProfileThemes",
   removed.All(n => typeof(AdminSettingsRequest).GetProperty(n) == null));
Ok("and has AlwaysStarkfinLook, a bool? so leaving it out leaves the setting alone",
   typeof(AdminSettingsRequest).GetProperty("AlwaysStarkfinLook")?.PropertyType == typeof(bool?));

var controllerMethods = typeof(ProfilesController).GetMethods(Any);
var gone = new[] { "SetProfileTheme", "ValidateTheme", "ThemeToStore" }
    .Where(n => controllerMethods.Any(m => m.Name == n)).ToList();
Ok("the controller has no SetProfileTheme, ValidateTheme or ThemeToStore", gone.Count == 0, string.Join(", ", gone));
var themeRoutes = controllerMethods
    .SelectMany(m => m.GetCustomAttributes<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
    .Where(a => a.Template != null && a.Template.Contains("theme", StringComparison.OrdinalIgnoreCase))
    .Select(a => a.Template).ToList();
Ok("and no route with theme in it", themeRoutes.Count == 0, string.Join(", ", themeRoutes));

Console.WriteLine();
Console.WriteLine("── An older page that still sends theme fields ─────────────────");

// ASP.NET Core binds [FromBody] with its JsonOptions, which start from the Web defaults.
// Jellyfin 12.4 (ApiServiceCollectionExtensions.AddJellyfinApi) copies these settings onto
// them from JsonDefaults.PascalCaseOptions; nothing sets UnmappedMemberHandling, so a
// property the request type does not have is skipped.
var mvc = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var pascal = JsonDefaults.PascalCaseOptions;
mvc.ReadCommentHandling = pascal.ReadCommentHandling;
mvc.WriteIndented = pascal.WriteIndented;
mvc.DefaultIgnoreCondition = pascal.DefaultIgnoreCondition;
mvc.NumberHandling = pascal.NumberHandling;
mvc.Converters.Clear();
foreach (var converter in pascal.Converters) mvc.Converters.Add(converter);
mvc.PropertyNamingPolicy = pascal.PropertyNamingPolicy;
Ok("Jellyfin's options leave unknown properties skipped",
   mvc.UnmappedMemberHandling == System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip);

T Bind<T>(string json, out Exception error)
{
    error = null;
    try { return JsonSerializer.Deserialize<T>(json, mvc); }
    catch (Exception e) { error = e; return default; }
}
var create = Bind<CreateProfileRequest>("{\"profileName\":\"Ruby\",\"avatarColor\":\"#AA0000\",\"theme\":\"crimson\"}", out var e1);
Ok("create with a theme still binds, keeping the rest", e1 == null && create?.ProfileName == "Ruby" && create.AvatarColor == "#AA0000", e1?.Message);
var update = Bind<UpdateProfileRequest>("{\"ProfileId\":\"" + RUBY + "\",\"ProfileName\":\"Ruby\",\"Theme\":\"\"}", out var e2);
Ok("update with an empty theme still binds", e2 == null && update?.ProfileId == RUBY && update.ProfileName == "Ruby", e2?.Message);
var admin = Bind<AdminSettingsRequest>("{\"maxProfilesPerUser\":3,\"defaultTheme\":\"crimson\",\"allowProfileThemes\":false}", out var e3);
Ok("admin settings with the old theme fields still bind, and leave the switch alone",
   e3 == null && admin?.MaxProfilesPerUser == 3 && admin.AlwaysStarkfinLook == null, e3?.Message);

// The configuration import reads the file with ProfilesBaseController.Read<T>.
var readJson = typeof(ProfilesBaseController).GetMethods(Any)
    .FirstOrDefault(m => m.Name == "Read" && m.IsGenericMethodDefinition && m.GetParameters().Length == 1
                         && m.GetParameters()[0].ParameterType == typeof(JsonElement));
Ok("the import's reader is reachable", readJson != null);
if (readJson != null)
{
    var exported = JsonDocument.Parse("{\"MaxProfilesPerUser\":2,\"DefaultTheme\":\"crimson\",\"AllowProfileThemes\":false,"
        + "\"Mappings\":[{\"ProfileUserId\":\"" + RUBY + "\",\"MasterUserId\":\"" + ALEX + "\",\"ProfileName\":\"Ruby\",\"Theme\":\"glass\"}]}").RootElement;
    var imported = (PluginConfiguration)readJson.MakeGenericMethod(typeof(PluginConfiguration)).Invoke(null, new object[] { exported });
    Ok("an export from 1.0.5 still imports, with its profiles",
       imported != null && imported.MaxProfilesPerUser == 2 && imported.Mappings.Count == 1 && imported.Mappings[0].ProfileName == "Ruby");
    var withLook = JsonDocument.Parse("{\"AlwaysStarkfinLook\":true}").RootElement;
    var importedOn = (PluginConfiguration)readJson.MakeGenericMethod(typeof(PluginConfiguration)).Invoke(null, new object[] { withLook });
    Ok("and an export with the switch on carries it", importedOn?.AlwaysStarkfinLook == true);
}

Console.WriteLine();
Console.WriteLine("── GET /preferences and POST /admin/settings ───────────────────");

var liveDir = NewDir();
dirs.Add(liveDir);
var plugin = new Plugin(new StubPaths(liveDir), new JellyfinXml());
var config = plugin.Configuration;
config.Mappings.Add(new ProfileMapping { ProfileUserId = ALEX, MasterUserId = ALEX, ProfileName = "Alex" });
config.Mappings.Add(new ProfileMapping { ProfileUserId = RUBY, MasterUserId = ALEX, ProfileName = "Ruby" });
plugin.SaveConfiguration();

var adminId = Guid.NewGuid();
var adminController = MakeController(adminId, UserManagerStub.Create(adminId, new UserDto { Policy = new UserPolicy { IsAdministrator = true } }));
var rubyController = MakeController(RUBY, UserManagerStub.Create(RUBY, new UserDto { Policy = new UserPolicy { IsAdministrator = false } }));

JsonElement? Preferences(ProfilesController c)
{
    var res = c.GetPreferences();
    var value = (res.Result as OkObjectResult)?.Value ?? res.Value;
    return value == null ? null : JsonSerializer.SerializeToElement(value);
}
bool LookIn(JsonElement? p, bool expected) =>
    p is JsonElement e && e.TryGetProperty("AlwaysStarkfinLook", out var v)
    && v.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);

var prefs = Preferences(rubyController);
Ok("preferences answer a profile", prefs != null);
Ok("with AlwaysStarkfinLook false on a new server", LookIn(prefs, false), prefs?.ToString());
Ok("and no Theme, DefaultTheme or AllowProfileThemes",
   prefs is JsonElement pe && !pe.TryGetProperty("Theme", out _) && !pe.TryGetProperty("DefaultTheme", out _)
   && !pe.TryGetProperty("AllowProfileThemes", out _));

var turnOn = new AdminSettingsRequest { AlwaysStarkfinLook = true };
var answer = adminController.UpdateAdminSettings(turnOn);
Ok("an administrator turns it on (" + answer?.GetType().Name + ")", answer is OkResult && config.AlwaysStarkfinLook);
Ok("which is saved to the file", new Plugin(new StubPaths(liveDir), new JellyfinXml()).Configuration.AlwaysStarkfinLook);
plugin = new Plugin(new StubPaths(liveDir), new JellyfinXml());
config = plugin.Configuration;
Ok("and every profile's preferences now say so", LookIn(Preferences(rubyController), true) && LookIn(Preferences(adminController), true));

adminController.UpdateAdminSettings(new AdminSettingsRequest { MaxProfilesPerUser = 4 });
Ok("a save that leaves it out leaves it on", config.AlwaysStarkfinLook && config.MaxProfilesPerUser == 4);

var refused = rubyController.UpdateAdminSettings(new AdminSettingsRequest { AlwaysStarkfinLook = false });
Ok("a profile that is not an administrator cannot turn it off",
   refused is ObjectResult { StatusCode: 403 } && config.AlwaysStarkfinLook);  // 1.1.10: 403, not 401

adminController.UpdateAdminSettings(new AdminSettingsRequest { AlwaysStarkfinLook = false });
Ok("the administrator turns it off again", !config.AlwaysStarkfinLook && LookIn(Preferences(rubyController), false));

foreach (var d in dirs) { try { Directory.Delete(d, true); } catch { } }

Console.WriteLine();
if (fails.Count > 0)
{
    foreach (var f in fails) Console.WriteLine("   - " + f);
    Console.WriteLine(pass + " passed, " + fails.Count + " failed");
    return 1;
}
Console.WriteLine(pass + " passed, 0 failed");
return 0;

// Built without its constructor: the real one wants Jellyfin's whole DI graph, and none
// of it is reached by these two routes apart from the user manager, which is stubbed.
static ProfilesController MakeController(Guid userId, IUserManager users)
{
    var c = (ProfilesController)RuntimeHelpers.GetUninitializedObject(typeof(ProfilesController));
    typeof(ProfilesBaseController).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(c, NullLogger.Instance);
    typeof(ProfilesBaseController).GetField("_userManager", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(c, users);
    var http = new DefaultHttpContext();
    http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("Jellyfin-UserId", userId.ToString()) }, "test"));
    c.ControllerContext = new ControllerContext { HttpContext = http };
    return c;
}

// Jellyfin 12.4's Emby.Server.Implementations.Serialization.MyXmlSerializer, as decompiled
// from the server's own DLL: the read is XmlSerializer over XmlReader.Create(stream) with
// default settings and no UnknownElement handler, the write an indented XmlTextWriter.
sealed class JellyfinXml : MediaBrowser.Model.Serialization.IXmlSerializer
{
    public object DeserializeFromStream(Type type, Stream stream)
    {
        using var reader = XmlReader.Create(stream);
        return new XmlSerializer(type).Deserialize(reader);
    }
    public void SerializeToStream(object obj, Stream stream)
    {
        using var w = new StreamWriter(stream, null, 1024, leaveOpen: true);
        using var xw = new XmlTextWriter(w) { Formatting = Formatting.Indented };
        new XmlSerializer(obj.GetType()).Serialize(xw, obj);
    }
    public void SerializeToFile(object obj, string file)
    {
        using var stream = new FileStream(file, FileMode.Create, FileAccess.Write);
        SerializeToStream(obj, stream);
    }
    public object DeserializeFromFile(Type type, string file)
    {
        using var stream = File.OpenRead(file);
        return DeserializeFromStream(type, stream);
    }
    public object DeserializeFromBytes(Type type, byte[] buffer) => DeserializeFromStream(type, new MemoryStream(buffer));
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
                    ? RuntimeHelpers.GetUninitializedObject(typeof(Jellyfin.Database.Implementations.Entities.User))
                    : null;
            case "GetUserDto":
                return _dto;
            default:
                throw new NotSupportedException("IUserManager." + targetMethod.Name + " is not modelled here");
        }
    }
}
