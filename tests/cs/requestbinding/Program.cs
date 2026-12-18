using System.Net;
using System.Reflection;
using System.Text;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Homestead.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// ─────────────────────────────────────────────────────────────────────────────
// Issue #33: "Can't create new profiles."
//
//   {"errors":{"":["The supplied value is invalid."],"request":["The request field is required."]}}
//
// That body is ASP.NET model binding giving up on the request as a whole. EnabledFolders
// was List<Guid>, and Jellyfin's JsonGuidConverter turns a string that is not a GUID into
// a FormatException rather than a JsonException — so instead of an error against
// "$.enabledFolders[0]" the formatter reports one against no field at all, and the action
// receives null. One library the form listed without an id gave its checkbox the value
// "undefined", and ticking it was enough.
//
// Only real binding reproduces this: Jellyfin's own JSON settings, the plugin's own
// request types, a real [ApiController] action, over HTTP. Deserializing by hand would
// throw where MVC returns 400, and would not show the shape the report showed.
//
// Point it at an older build by building that checkout and running this from it.
// ─────────────────────────────────────────────────────────────────────────────

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail == null ? "" : "  — " + detail)); }
}

var builder = WebApplication.CreateBuilder();
builder.Logging.ClearProviders();
builder.WebHost.UseUrls("http://127.0.0.1:0");
builder.Services.AddControllers()
    .AddApplicationPart(typeof(BindingController).Assembly)
    // Exactly Jellyfin.Server's ApiServiceCollectionExtensions.AddJellyfinApi.
    .AddJsonOptions(options =>
    {
        var jsonOptions = JsonDefaults.PascalCaseOptions;
        options.JsonSerializerOptions.ReadCommentHandling = jsonOptions.ReadCommentHandling;
        options.JsonSerializerOptions.WriteIndented = jsonOptions.WriteIndented;
        options.JsonSerializerOptions.DefaultIgnoreCondition = jsonOptions.DefaultIgnoreCondition;
        options.JsonSerializerOptions.NumberHandling = jsonOptions.NumberHandling;
        options.JsonSerializerOptions.Converters.Clear();
        foreach (var converter in jsonOptions.Converters) options.JsonSerializerOptions.Converters.Add(converter);
        options.JsonSerializerOptions.PropertyNamingPolicy = jsonOptions.PropertyNamingPolicy;
    });

var app = builder.Build();
app.MapControllers();
await app.StartAsync();
var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First();
var http = new HttpClient { BaseAddress = new Uri(address) };

// What the create form sends, near enough; only enabledFolders varies.
string Body(string folders) =>
    "{\"profileName\":\"Kids\",\"pin\":\"\",\"avatarColor\":\"#00A4DC\",\"maxParentalRating\":null,"
    + "\"blockedTags\":[],\"allowedTags\":[],\"masterPin\":null,\"lockoutMinutes\":5,"
    + "\"bypassPinOnLocalNetwork\":false,\"allowedDeviceIds\":[],\"enabledFolders\":" + folders + "}";

async Task<(HttpStatusCode Status, string Text)> Post(string route, string body)
{
    var res = await http.PostAsync(route, new StringContent(body, Encoding.UTF8, "application/json"));
    return (res.StatusCode, await res.Content.ReadAsStringAsync());
}

const string Good = "f137a2dd21bbc1b99aa5c0f6bf02a805";

foreach (var route in new[] { "create", "update" })
{
    Console.WriteLine();
    Console.WriteLine($"── POST {route}: what binds ─────────────────────────────────────");

    var baseline = await Post(route, Body("null"));
    Ok("no libraries ticked", baseline.Status == HttpStatusCode.OK, baseline.Text);

    var good = await Post(route, Body($"[\"{Good}\"]"));
    Ok("a library id as the server writes it", good.Status == HttpStatusCode.OK, good.Text);

    var undefinedId = await Post(route, Body($"[\"{Good}\",\"undefined\"]"));
    Ok("a checkbox whose library had no id does not fail the request (the report)",
        undefinedId.Status == HttpStatusCode.OK, undefinedId.Text);

    var empty = await Post(route, Body("[\"\"]"));
    Ok("nor does an empty one", empty.Status == HttpStatusCode.OK, empty.Text);
}

Console.WriteLine();
Console.WriteLine("── The household remote's bodies, as the iPhone app sends them ─");
{
    var play = await Post("remote-play",
        "{\"itemIds\":[\"" + Good + "\"],\"playCommand\":\"PlayNow\",\"startPositionTicks\":6000000000,\"subtitleStreamIndex\":-1}");
    Ok("a Play binds", play.Status == HttpStatusCode.OK && play.Text.Contains(Good + "|PlayNow|6000000000|-1"), play.Text);
    var seek = await Post("remote-playstate", "{\"command\":\"Seek\",\"seekPositionTicks\":1234}");
    Ok("a seek binds", seek.Status == HttpStatusCode.OK && seek.Text.Contains("Seek|1234"), seek.Text);
    var volume = await Post("remote-command", "{\"name\":\"SetVolume\",\"arguments\":{\"Volume\":\"30\"}}");
    Ok("a volume binds", volume.Status == HttpStatusCode.OK && volume.Text.Contains("SetVolume|Volume=30"), volume.Text);
}

Console.WriteLine();
Console.WriteLine("── The profile switch's bodies, as the apps send them ─────");
{
    var pascal = await Post("remote-switch", "{\"ProfileId\":\"" + Good + "\"}");
    Ok("a switch binds, PascalCase as the protocol writes it", pascal.Status == HttpStatusCode.OK && pascal.Text.Contains(Good), pascal.Text);
    var camel = await Post("remote-switch", "{\"profileId\":\"" + Good + "\"}");
    Ok("  and camelCase", camel.Status == HttpStatusCode.OK && camel.Text.Contains(Good), camel.Text);
    var junk = await Post("remote-switch", "{\"ProfileId\":\"undefined\"}");
    Ok("  a profile id that isn't one still binds, so the route can say what was wrong (issue #33)",
        junk.Status == HttpStatusCode.OK && junk.Text.Contains("undefined"), junk.Text);
    var state = await Post("remote-switch-state", "{\"State\":\"WaitingForPin\"}");
    Ok("a state binds", state.Status == HttpStatusCode.OK && state.Text.Contains("WaitingForPin"), state.Text);
    var pin = await Post("remote-switch-pin", "{\"Pin\":\"0123\"}");
    Ok("a PIN binds as text, keeping its leading zero", pin.Status == HttpStatusCode.OK && pin.Text.Contains("0123"), pin.Text);
    // An empty body must reach the route, which answers in plain text (EmptyBodyBehavior.Allow); without
    // it MVC answers its own 400 problem body first (the control route, written as Play's are).
    var control = await Post("remote-switch-strict", "");
    Ok("control: a route written as Play's are answers an empty body with MVC's own 400", control.Status == HttpStatusCode.BadRequest && !control.Text.Contains("(none)"), control.Status + " " + control.Text);
    var none1 = await Post("remote-switch", "");
    var none4 = await Post("remote-switch-state", "");
    var none5 = await Post("remote-switch-pin", "");
    Ok("an empty body reaches steps 1, 4 and 5 as no request", new[] { none1, none4, none5 }.All(r => r.Status == HttpStatusCode.OK && r.Text == "(null)"),
        string.Join(" | ", new[] { none1, none4, none5 }.Select(r => r.Status + " " + r.Text)));
}

Console.WriteLine();
Console.WriteLine("── The held play's body, as the TVs send it ──────────────");
{
    var pascal = await Post("remote-held-play", "{\"PinKind\":\"Household\"}");
    Ok("a held play binds, PascalCase as the protocol writes it", pascal.Status == HttpStatusCode.OK && pascal.Text.Contains("Household"), pascal.Text);
    var camel = await Post("remote-held-play", "{\"pinKind\":\"TVOnly\"}");
    Ok("  and camelCase", camel.Status == HttpStatusCode.OK && camel.Text.Contains("TVOnly"), camel.Text);
    var junk = await Post("remote-held-play", "{\"PinKind\":\"Lock\"}");
    Ok("  a kind that isn't one still binds, so the route can say what was wrong", junk.Status == HttpStatusCode.OK && junk.Text.Contains("Lock"), junk.Text);
    var none = await Post("remote-held-play", "");
    Ok("an empty body reaches H1 as no request", none.Status == HttpStatusCode.OK && none.Text == "(null)", none.Status + " " + none.Text);
}

Console.WriteLine();
Console.WriteLine("── A member's own picture, as the apps send it ───────────");
{
    var pascal = await Post("me-picture", "{\"ProfileImage\":\"data:image/png;base64,AAAA\"}");
    Ok("a picture binds, PascalCase as the apps write it", pascal.Status == HttpStatusCode.OK && pascal.Text.Contains("data:image/png"), pascal.Text);
    var camel = await Post("me-picture", "{\"profileImage\":\"data:image/png;base64,AAAA\"}");
    Ok("  and camelCase", camel.Status == HttpStatusCode.OK && camel.Text.Contains("data:image/png"), camel.Text);
    var none = await Post("me-picture", "");
    Ok("an empty body reaches the route as no request, so no session is 401 and no picture its own 400",
        none.Status == HttpStatusCode.OK && none.Text == "(null)", none.Status + " " + none.Text);
}
var realOwn = typeof(CreateProfileRequest).Assembly.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesController", true)
    .GetMethod("SetOwnPicture")?.GetParameters().FirstOrDefault();
var fromBody = realOwn?.GetCustomAttributes(typeof(FromBodyAttribute), false).Cast<FromBodyAttribute>().FirstOrDefault();
Ok("the real route is written the same way (EmptyBodyBehavior.Allow)", fromBody?.EmptyBodyBehavior == EmptyBodyBehavior.Allow);

await app.StopAsync();

Console.WriteLine();
Console.WriteLine("── What the controller makes of them ───────────────────────────");

var tfm = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Name;
var baseCtl = typeof(CreateProfileRequest).Assembly.GetType("Jellyfin.Plugin.Homestead.Controllers.ProfilesBaseController", true);
var parse = baseCtl.GetMethod("ParseFolderIds", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
Ok("library ids are parsed in one place", parse != null);
if (parse != null)
{
    var ids = (List<Guid>)parse.Invoke(null, new object[] { new List<string> { Good, "undefined", "", Good } });
    Ok("the real id is kept, once", ids.Count == 1 && ids[0] == Guid.Parse(Good));
    Ok("and null still means \"inherit\", not \"none\"", parse.Invoke(null, new object[] { null }) == null);
}

static string RepoRoot()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !File.Exists(Path.Combine(d.FullName, "Jellyfin.Plugin.Homestead.csproj"))) d = d.Parent;
    return d?.FullName ?? throw new InvalidOperationException("no repository root");
}

var src = File.ReadAllText(Path.Combine(RepoRoot(), "Controllers", "ProfilesController.cs"));
Ok("/libraries no longer lists a library with no id",
    src.Contains(".Where(f => Guid.TryParse(f.ItemId, out var parsed) && parsed != Guid.Empty)"));

Console.WriteLine();
Console.WriteLine("  " + pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;

[ApiController]
[Route("")]
public class BindingController : ControllerBase
{
    [HttpPost("create")]
    public ActionResult Create([FromBody] CreateProfileRequest request) => Ok(request.ProfileName);

    [HttpPost("update")]
    public ActionResult Update([FromBody] UpdateProfileRequest request) => Ok(request.ProfileName);

    [HttpPost("remote-play")]
    public ActionResult RemotePlay([FromBody] RemotePlayRequest request)
        => Ok(string.Join(",", request.ItemIds ?? new List<string>()) + "|" + request.PlayCommand + "|"
            + request.StartPositionTicks + "|" + request.SubtitleStreamIndex);

    [HttpPost("remote-playstate")]
    public ActionResult RemotePlaystate([FromBody] RemotePlaystateRequest request)
        => Ok(request.Command + "|" + request.SeekPositionTicks);

    [HttpPost("remote-command")]
    public ActionResult RemoteCommand([FromBody] RemoteGeneralCommandRequest request)
        => Ok(request.Name + "|" + string.Join(",", (request.Arguments ?? new Dictionary<string, string>()).Select(kv => kv.Key + "=" + kv.Value)));

    [HttpPost("remote-switch")]
    public ActionResult RemoteSwitch([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchRequest request) => Ok(request == null ? "(null)" : request.ProfileId ?? "(none)");

    // The plugin compiles with nullable reference types on, so a non-nullable body parameter is required.
#nullable enable
    [HttpPost("remote-switch-strict")]
    public ActionResult RemoteSwitchStrict([FromBody] RemoteSwitchRequest request) => Ok(request == null ? "(null)" : request.ProfileId ?? "(none)");
#nullable disable

    [HttpPost("remote-switch-state")]
    public ActionResult RemoteSwitchState([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchStateRequest request) => Ok(request == null ? "(null)" : request.State ?? "(none)");

    [HttpPost("remote-switch-pin")]
    public ActionResult RemoteSwitchPin([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteSwitchPinRequest request) => Ok(request == null ? "(null)" : request.Pin ?? "(none)");

    [HttpPost("me-picture")]
    public ActionResult MePicture([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] OwnPictureRequest request) => Ok(request == null ? "(null)" : request.ProfileImage ?? "(none)");

    [HttpPost("remote-held-play")]
    public ActionResult RemoteHeldPlay([FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RemoteHeldPlayRequest request) => Ok(request == null ? "(null)" : request.PinKind ?? "(none)");
}
