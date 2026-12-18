using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead: who the plugin says it is, and that nothing of the old names is left to answer.
//
//   1. The plugin id, name, version and configuration file are Homestead's own.
//   2. Every route the plugin serves is under /plugins/homestead, and none is under
//      /plugins/profiles (upstream Bonfire's base path, which this plugin must never share).
//   3. The embedded web files call /plugins/homestead only, and set no X-Bonfire header.
//   4. The assembly holds no type in the old Jellyfin.Profiles namespace.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else
    {
        fails.Add(name + (detail is null ? "" : "  — " + detail));
        Console.WriteLine("  FAIL  " + name + (detail is null ? "" : "  — " + detail));
    }
}

static string RepoRoot()
{
    var d = AppContext.BaseDirectory;
    while (d != null && !File.Exists(Path.Combine(d, "Jellyfin.Plugin.Homestead.csproj")))
        d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    return d ?? throw new Exception("could not find the repository root");
}

var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(
    Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Name;
var asm = Assembly.LoadFrom(Path.Combine(RepoRoot(), "bin", "Release", tfm, "Jellyfin.Plugin.Homestead.dll"));

Console.WriteLine("── Identity ──────────────────────────────────────────────────────");
Ok("the assembly is Jellyfin.Plugin.Homestead", asm.GetName().Name == "Jellyfin.Plugin.Homestead");
Ok("its version is 1.1.23.0", asm.GetName().Version?.ToString() == "1.1.23.0", asm.GetName().Version?.ToString());

var pluginType = asm.GetType("Jellyfin.Plugin.Homestead.Plugin", true);
var plugin = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(pluginType);
string Prop(string n) => pluginType.GetProperty(n).GetValue(plugin)?.ToString();
Ok("the plugin id is Homestead's own", Prop("Id") == "68bb3508-b0de-4bd6-891d-af10bcb96bbf", Prop("Id"));
Ok("it is not upstream Bonfire's id", Prop("Id") != "b1462fca-774b-4b13-8d02-e2d4f2bc18b9");
Ok("it is not the id of the earlier private build", Prop("Id") != "e1794c99-4475-4e4a-9040-52573e64ff80");
// The settings page and the client script read the configuration by the plugin id
// (ApiClient.getPluginConfiguration). They kept the earlier private build's id from the
// rename of 15 Nov until 7 Dec, so the settings page could not load its settings.
foreach (var file in new[] { "Web/profilesDashboard.html", "Web/profiles.js", "docs/developer-api.md" })
{
    var text = File.ReadAllText(Path.Combine(RepoRoot(), file));
    Ok(file + " uses the plugin's own id", text.Contains(Prop("Id")) && !text.Contains("e1794c99-4475-4e4a-9040-52573e64ff80"));
}
Ok("the name is Homestead", Prop("Name") == "Homestead", Prop("Name"));
Ok("the configuration file is Jellyfin.Plugin.Homestead.xml", Prop("ConfigurationFileName") == "Jellyfin.Plugin.Homestead.xml", Prop("ConfigurationFileName"));

Console.WriteLine("── Routes ────────────────────────────────────────────────────────");
var controllers = asm.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract).ToList();
Ok("the plugin has a controller", controllers.Count > 0);
var templates = new List<string>();
foreach (var c in controllers)
{
    var baseRoute = c.GetCustomAttributes<RouteAttribute>(true).Select(r => r.Template).FirstOrDefault() ?? "";
    foreach (var m in c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
    {
        foreach (var h in m.GetCustomAttributes<HttpMethodAttribute>(true))
            templates.Add((baseRoute + "/" + (h.Template ?? "")).Trim('/'));
    }
}
Ok("the controller has routes (" + templates.Count + ")", templates.Count > 30, templates.Count.ToString());
Ok("every route is under plugins/homestead", templates.All(t => t.StartsWith("plugins/homestead", StringComparison.OrdinalIgnoreCase)),
    string.Join(", ", templates.Where(t => !t.StartsWith("plugins/homestead", StringComparison.OrdinalIgnoreCase)).Take(5)));
Ok("no route is under /plugins/profiles any more", !templates.Any(t => t.StartsWith("plugins/profiles", StringComparison.OrdinalIgnoreCase)));
Ok("the routes that open a profile are where the apps expect them",
    new[] { "list", "switch", "verify-pin", "create", "update", "delete", "admin/mappings" }
        .All(s => templates.Contains("plugins/homestead/" + s, StringComparer.OrdinalIgnoreCase)));

// 1.1.19: the device list's routes are removed with the per-profile allowlist.
Ok("no devices routes (devices, devices/delete, merge, merge-duplicates, rename)",
    !templates.Any(t => t.Equals("plugins/homestead/devices", StringComparison.OrdinalIgnoreCase)
        || t.StartsWith("plugins/homestead/devices/", StringComparison.OrdinalIgnoreCase)));
Ok("and no duplicate avatar-settings route", !templates.Contains("plugins/homestead/admin/avatars/settings", StringComparer.OrdinalIgnoreCase));
// 1.1.19 (owner, 13 Dec): per-profile library artwork is removed, with its routes.
Ok("no library-artwork or library-art routes",
    !templates.Any(t => t.StartsWith("plugins/homestead/library-art", StringComparison.OrdinalIgnoreCase)));
// 1.1.20: the safe library pictures' admin routes, administrators only.
Ok("the safe library pictures' admin routes", new[] { "admin/library-art", "admin/library-art/regenerate", "admin/library-art/skip" }
    .All(s => templates.Contains("plugins/homestead/" + s, StringComparer.OrdinalIgnoreCase)));

// 1.1.19: the household-link routes, refusing since 1.1.6, are removed.
Ok("no household-link routes (links/, homestead/homestead or bonfire/)",
    !templates.Any(t => t.StartsWith("plugins/homestead/links/", StringComparison.OrdinalIgnoreCase))
    && !templates.Any(t => t.StartsWith("plugins/homestead/homestead/", StringComparison.OrdinalIgnoreCase)
        || t.IndexOf("/bonfire/", StringComparison.OrdinalIgnoreCase) >= 0));

Console.WriteLine("── Embedded web files ────────────────────────────────────────────");
var resources = asm.GetManifestResourceNames().Where(n => n.EndsWith(".js") || n.EndsWith(".html") || n.EndsWith(".css") || n.EndsWith(".json")).ToList();
Ok("the web files are embedded (" + resources.Count + ")", resources.Count > 5);
string Read(string n) { using var s = asm.GetManifestResourceStream(n); using var r = new StreamReader(s); return r.ReadToEnd(); }
var bad = resources.Where(n => { var t = Read(n); return t.Contains("plugins/profiles") || t.Contains("X-Bonfire") || t.Contains("__BONFIRE"); }).ToList();
Ok("none names /plugins/profiles, X-Bonfire or __BONFIRE", bad.Count == 0, string.Join(", ", bad));
Ok("the script calls /plugins/homestead", Read("Jellyfin.Plugin.Homestead.Web.profiles.js").Contains("plugins/homestead/"));

Console.WriteLine("── Namespaces ────────────────────────────────────────────────────");
var old = asm.GetTypes().Where(t => (t.Namespace ?? "").StartsWith("Jellyfin.Profiles")).Select(t => t.FullName).ToList();
Ok("no type is left in the old Jellyfin.Profiles namespace", old.Count == 0, string.Join(", ", old.Take(5)));

Console.WriteLine();
Console.WriteLine(fails.Count == 0 ? $"  {pass} passed, 0 failed" : $"  {pass} passed, {fails.Count} failed");
foreach (var f in fails) Console.WriteLine("    FAILED: " + f);
return fails.Count == 0 ? 0 : 1;
