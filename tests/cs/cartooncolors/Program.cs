using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Homestead.Configuration;

// ─────────────────────────────────────────────────────────────────────────────
// Homestead 1.1.18 (lead, 12 Dec): the server owns a built-in cartoon's colour.
//
// Whenever a profile's stored picture is one of the built-in cartoons (recognised by its
// SHA-256, as the apps recognise it), its avatar colour is the catalogue's colour for it,
// whatever a client sent: on /create, /update and me/picture, and once at start-up for
// profiles saved before. A cartoon is opaque, so its cut-out flag is cleared too (lead, 12 Dec).
// Letters and uploads are left alone.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  — " + detail)); }
}

static string RepoRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("no repository root");
}

const BindingFlags Any = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
var root = RepoRoot();
var asm = typeof(PluginConfiguration).Assembly;
var type = asm.GetType("Jellyfin.Plugin.Homestead.Auth.CartoonColors");
var of = type?.GetMethod("Of", Any);
var correctAll = type?.GetMethod("CorrectAll", Any);

Console.WriteLine();
Console.WriteLine("── Recognising a cartoon by its bytes ──────────────────────────");
Ok("Auth.CartoonColors.Of and CorrectAll exist", of != null && correctAll != null);
if (of == null || correctAll == null) { Console.WriteLine(pass + " passed, " + fails.Count + " failed"); return 1; }

byte[] Png(string slug) => File.ReadAllBytes(Path.Combine(root, "Web", "starter-avatars", slug + ".png"));
string Of(byte[] b) => (string)of.Invoke(null, new object[] { b });
var fox = Png("fox");
var ghost = Png("ghost");
var photo = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5 };
Ok("the fox's bytes give the fox's colour (#FFDEAA)", Of(fox) == "#FFDEAA", Of(fox));
Ok("the ghost's give #6E55AA", Of(ghost) == "#6E55AA", Of(ghost));
Ok("the retired sunrise is still a cartoon (#FFAA78)", Of(Png("sunrise")) == "#FFAA78");
Ok("a photo gives none", Of(photo) == null);
Ok("nothing gives none", Of(null) == null && Of(Array.Empty<byte>()) == null);
var foxPlusOne = fox.Concat(new byte[] { 0 }).ToArray();
Ok("a byte more than the fox is not the fox", Of(foxPlusOne) == null);

Console.WriteLine();
Console.WriteLine("── The one-time correction of an old configuration ─────────────");
Guid G(int n) => new Guid(n, 0, 0, new byte[8]);
var pictures = new Dictionary<Guid, byte[]>
{
    [G(1)] = fox, [G(2)] = ghost, [G(3)] = photo, [G(5)] = fox, [G(6)] = ghost,
};
ProfileMapping Row(int n, string color, string image, bool transparent = false) => new ProfileMapping
{
    ProfileUserId = G(n), MasterUserId = G(1), ProfileName = "p" + n, AvatarColor = color,
    ProfileImage = image, TransparentAvatar = transparent
};
const string Img = "/plugins/homestead/image/x?k=aaaa";
var rows = new List<ProfileMapping>
{
    Row(1, "#00A4DC", Img),                 // fox with Bonfire's default blue
    Row(2, "#826CB9", Img),                 // ghost with Swift's old tint
    Row(3, "#E50914", Img),                 // an upload
    Row(4, "#EAB308", null),                // a letter
    Row(5, "#ffdeaa", Img),                 // fox, already right (other case)
    Row(6, "#123456", Img, transparent: true), // ghost marked cut-out
};
Func<Guid, byte[]> read = id => pictures.TryGetValue(id, out var b) ? b : null;
int Correct() => (int)correctAll.Invoke(null, new object[] { rows, read });
var first = Correct();
Ok("three rows are corrected (fox, ghost, the cut-out ghost)", first == 3, first.ToString());
Ok("the fox gets #FFDEAA", rows[0].AvatarColor == "#FFDEAA", rows[0].AvatarColor);
Ok("the ghost gets #6E55AA", rows[1].AvatarColor == "#6E55AA", rows[1].AvatarColor);
Ok("an upload keeps its colour", rows[2].AvatarColor == "#E50914");
Ok("a letter keeps its colour", rows[3].AvatarColor == "#EAB308");
Ok("a colour already right in another case isn't rewritten", rows[4].AvatarColor == "#ffdeaa");
Ok("the cut-out ghost gets its colour and is opaque again", rows[5].AvatarColor == "#6E55AA" && !rows[5].TransparentAvatar);
Ok("a second run changes nothing", Correct() == 0);
var flagOnly = new List<ProfileMapping> { Row(1, "#FFDEAA", Img, transparent: true) };
Ok("a cartoon with the right colour but the cut-out flag is corrected too", (int)correctAll.Invoke(null, new object[] { flagOnly, read }) == 1 && !flagOnly[0].TransparentAvatar);
var cutUpload = new List<ProfileMapping> { Row(3, "#E50914", Img, transparent: true) };
Ok("an upload keeps its cut-out flag", (int)correctAll.Invoke(null, new object[] { cutUpload, read }) == 0 && cutUpload[0].TransparentAvatar);
var missing = new List<ProfileMapping> { Row(7, "#00A4DC", Img) };
Ok("a picture that can't be read changes nothing", (int)correctAll.Invoke(null, new object[] { missing, read }) == 0 && missing[0].AvatarColor == "#00A4DC");

Console.WriteLine();
Console.WriteLine("── Where the server applies it ─────────────────────────────────");
var ctl = File.ReadAllText(Path.Combine(root, "Controllers", "ProfilesController.cs"));
string Between(string from, string to) { var a = ctl.IndexOf(from, StringComparison.Ordinal); var b = a < 0 ? -1 : ctl.IndexOf(to, a + from.Length, StringComparison.Ordinal); return a < 0 || b < 0 ? "" : ctl.Substring(a, b - a); }
var create = Between("private async Task<ActionResult<object>> CreateProfileCore(", "\n        }\n");
Ok("/create stores the cartoon's colour after the picture is written, and makes it opaque",
   create.Contains("CartoonColorOf(targetUser.Id)") && create.Contains("row.TransparentAvatar = false"));
// 1.1.22: /update and update-partial share UpdateProfileCore.
var update = Between("private async Task<ActionResult> UpdateProfileCore(", "\n        }\n");
Ok("/update stores it whenever the stored picture is a cartoon, and makes it opaque",
   update.Contains("CartoonColorOf(") && update.Contains("mappingEntry.AvatarColor = ") && update.Contains("mappingEntry.TransparentAvatar = false"));
var own = Between("[HttpPost(\"me/picture\")]", "return Ok(new OwnPictureAnswer");
Ok("me/picture stores it, and makes a cartoon opaque", own.Contains("CartoonColorOf(callerId)") && own.Contains("row.TransparentAvatar = false"));
var ownAnswer = Between("[HttpPost(\"me/picture\")]", "\n        }\n");
Ok("me/picture answers with the colour", ownAnswer.Contains("AvatarColor = "));
var boot = File.ReadAllText(Path.Combine(root, "Injection", "ProfilesBootstrapTask.cs"));
Ok("start-up runs the correction and logs how many", boot.Contains("CorrectCartoonColors();") && boot.Contains("CartoonColors.CorrectAll(") && boot.Contains("{Count}"));

Console.WriteLine();
Console.WriteLine(pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;
