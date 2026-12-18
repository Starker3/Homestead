using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

// ─────────────────────────────────────────────────────────────────────────────
// a new profile's libraries are "All libraries" or "Selected libraries",
// and Selected needs at least one library.
//
// The wire format doesn't change: enabledFolders null is All libraries (and what every
// older app sends by default), a list is Selected. Homestead's create can't tell an older
// app's default from a choice, so it doesn't refuse a missing age limit or type. What it
// refuses is a Selected list that leaves the profile no library at all: empty, all junk, or
// only libraries the main account can't see itself. That profile used to be created and
// saw nothing.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  — " + detail)); }
}

const BindingFlags Flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
var asm = typeof(Jellyfin.Plugin.Homestead.RatingChoice).Assembly;
var baseType = asm.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true);
var check = baseType.GetMethod("CheckCreateLibraries", Flags);
var message = (string)baseType.GetField("ChooseOneLibraryMessage", Flags)?.GetValue(null);

Console.WriteLine();
Console.WriteLine("── The check exists ────────────────────────────────────────────");
Ok("ProfilesBaseController.CheckCreateLibraries exists", check != null);
Ok("its message is \"Choose at least one library.\"", message == "Choose at least one library.", message);
if (check == null) { Console.WriteLine(pass + " passed, " + fails.Count + " failed"); return 1; }

var movies = Guid.Parse("11111111-1111-1111-1111-111111111111");
var shows = Guid.Parse("22222222-2222-2222-2222-222222222222");
var hidden = Guid.Parse("33333333-3333-3333-3333-333333333333");
var accessible = new HashSet<Guid> { movies, shows };
string Check(List<string> folders) => (string)check.Invoke(null, new object[] { folders, accessible });

Console.WriteLine();
Console.WriteLine("── All libraries, as every app sends it ────────────────────────");
Ok("null (All libraries) is accepted", Check(null) == null);

Console.WriteLine();
Console.WriteLine("── Selected libraries ──────────────────────────────────────────");
Ok("one library the main account has is accepted", Check(new List<string> { movies.ToString() }) == null);
Ok("two are accepted", Check(new List<string> { movies.ToString(), shows.ToString("N") }) == null);
Ok("one good id next to junk is accepted (the junk is dropped as before)", Check(new List<string> { "junk", shows.ToString() }) == null);
Ok("an empty list is refused", Check(new List<string>()) == message);
Ok("only junk is refused", Check(new List<string> { "junk", "" }) == message);
Ok("only a library the main account can't see is refused", Check(new List<string> { hidden.ToString() }) == message);
Ok("Guid.Empty is refused", Check(new List<string> { Guid.Empty.ToString() }) == message);

Console.WriteLine();
Console.WriteLine("── Create calls it before the account is made ──────────────────");
// Read from the source: the refusal has to come before ProfileAccountProvisioner.CreateAsync,
// or a refused create would leave a half-built account to clean up.
var root = AppContext.BaseDirectory;
while (root != null && !System.IO.File.Exists(System.IO.Path.Combine(root, "Jellyfin.Plugin.Homestead.csproj"))) root = System.IO.Path.GetDirectoryName(root);
var src = System.IO.File.ReadAllText(System.IO.Path.Combine(root, "Controllers", "ProfilesController.cs"));
int core = src.IndexOf("private async Task<ActionResult<object>> CreateProfileCore(", StringComparison.Ordinal);
int call = core < 0 ? -1 : src.IndexOf("CheckCreateLibraries(", core, StringComparison.Ordinal);
int provision = core < 0 ? -1 : src.IndexOf("ProfileAccountProvisioner.CreateAsync(", core, StringComparison.Ordinal);
Ok("CreateProfileCore calls CheckCreateLibraries", call > 0);
Ok("before it creates the account", call > 0 && provision > 0 && call < provision);
// 1.1.22 (lead 16 Dec): /update refuses such a list too. It gave the profile no
// libraries at all; "every library" is null or allLibraries: true. tests/cs/updatefields drives it.
int updateRoute = src.IndexOf("private async Task<ActionResult> UpdateProfileCore(", StringComparison.Ordinal);
int update = updateRoute < 0 ? -1 : src.IndexOf("CheckCreateLibraries(", updateRoute, StringComparison.Ordinal);
int updateWrite = updateRoute < 0 ? -1 : src.IndexOf("_userManager.UpdatePolicyAsync(", updateRoute, StringComparison.Ordinal);
Ok("UpdateProfile calls it too (1.1.22), before it writes the account", update > 0 && updateWrite > 0 && update < updateWrite, update + " / " + updateWrite);

Console.WriteLine();
Console.WriteLine(pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;
