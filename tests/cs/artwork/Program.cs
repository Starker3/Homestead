// folder pictures are taken off for accounts with
// content restrictions, in every answer that carries Jellyfin's item DTOs.
//
// Drives RestrictedArtworkFilter against each DTO shape Jellyfin's controllers return, for a
// restricted account, an adult, an account that can't be found and a caller with no account.
//
//   dotnet run --project tests/cs/artwork -c Release

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Homestead.Auth;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Search;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

int pass = 0;
var fails = new List<string>();
void Ok(string name, bool cond, string detail = null)
{
    if (cond) { pass++; Console.WriteLine("  PASS  " + name); }
    else { fails.Add(name); Console.WriteLine("  FAIL  " + name + (detail is null ? "" : "  — " + detail)); }
}

var world = new World();
User NewUser(string name) { var u = new User(name, "Jellyfin.Server.Implementations.Users.DefaultAuthenticationProvider", "x"); world.Users[u.Id] = u; return u; }
var adult = NewUser("adult"); adult.SetPermission(PermissionKind.EnableAllFolders, true);
var kid = NewUser("kid"); kid.SetPermission(PermissionKind.EnableAllFolders, true); kid.MaxParentalRatingScore = 10;
var tagged = NewUser("tagged"); tagged.SetPermission(PermissionKind.EnableAllFolders, true); tagged.SetPreference(PreferenceKind.BlockedTags, new[] { "adult" });
var someLibraries = NewUser("libs"); someLibraries.SetPermission(PermissionKind.EnableAllFolders, false);

var library = Guid.NewGuid(); world.Kinds[library] = "CollectionFolder";
var movieId = Guid.NewGuid(); world.Kinds[movieId] = "Movie";
var seriesId = Guid.NewGuid(); world.Kinds[seriesId] = "Series";
var users = World.Create<IUserManager>(world);
var libraryManager = World.Create<ILibraryManager>(world);

BaseItemDto Folder(BaseItemKind kind) => new()
{
    Id = Guid.NewGuid(), Type = kind, Name = kind.ToString(),
    ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "p1", [ImageType.Thumb] = "t1" },
    BackdropImageTags = new[] { "b1" },
    ImageBlurHashes = new Dictionary<ImageType, Dictionary<string, string>> { [ImageType.Primary] = new() { ["p1"] = "LKO2" } },
    PrimaryImageAspectRatio = 1.5,
};
BaseItemDto Movie() => new()
{
    Id = movieId, Type = BaseItemKind.Movie, Name = "Movie",
    ImageTags = new Dictionary<ImageType, string> { [ImageType.Primary] = "own" },
    BackdropImageTags = new[] { "ownb" },
    ParentBackdropItemId = library, ParentBackdropImageTags = new[] { "libb" },
    ParentLogoItemId = library, ParentLogoImageTag = "libl",
    ParentArtItemId = library, ParentArtImageTag = "liba",
    ParentThumbItemId = seriesId, ParentThumbImageTag = "seriest",
    ImageBlurHashes = new Dictionary<ImageType, Dictionary<string, string>>
    {
        [ImageType.Primary] = new() { ["own"] = "AAA" },
        [ImageType.Backdrop] = new() { ["libb"] = "BBB", ["ownb"] = "CCC" },
        [ImageType.Logo] = new() { ["libl"] = "DDD" },
    },
};

object Run(object value, Guid? caller, Dictionary<string, object> route = null, bool apiKey = false, Jellyfin.Plugin.Homestead.LibraryArt.ISafeArtSource art = null)
{
    var filter = art == null
        ? new RestrictedArtworkFilter(users, NullLogger<RestrictedArtworkFilter>.Instance, libraryManager)
        : new RestrictedArtworkFilter(users, NullLogger<RestrictedArtworkFilter>.Instance, libraryManager, art);
    var claims = new List<Claim>();
    if (caller.HasValue) claims.Add(new Claim("Jellyfin-UserId", caller.Value.ToString("N")));
    if (apiKey) claims.Add(new Claim("Jellyfin-IsApiKey", "True"));
    var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
    var rd = new RouteData();
    foreach (var kv in route ?? new()) rd.Values[kv.Key] = kv.Value;
    var actx = new ActionContext(http, rd, new ActionDescriptor());
    var result = new ObjectResult(value);
    var ctx = new ResultExecutingContext(actx, new List<IFilterMetadata>(), result, null);
    filter.OnResultExecutionAsync(ctx, () => Task.FromResult(new ResultExecutedContext(actx, new List<IFilterMetadata>(), ctx.Result, null))).GetAwaiter().GetResult();
    return ((ObjectResult)ctx.Result).Value;
}
bool Bare(BaseItemDto d) => d.ImageTags == null && d.BackdropImageTags == null && d.ImageBlurHashes == null && d.PrimaryImageAspectRatio == null;
bool Whole(BaseItemDto d) => d.ImageTags?.Count == 2 && d.BackdropImageTags?.Length == 1 && d.ImageBlurHashes != null && d.PrimaryImageAspectRatio == 1.5;

Console.WriteLine();
Console.WriteLine("── Who: accounts with content restrictions, and nobody else ────");
{
    Ok("a rating limit: a library's pictures are taken off", Bare((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), kid.Id)));
    Ok("blocked tags: the same", Bare((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), tagged.Id)));
    // an account limited only by which libraries it sees gets Jellyfin's
    // library pictures back: every title in a library it sees is one it may open.
    Ok("only some libraries: a library keeps Jellyfin's picture", Whole((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), someLibraries.Id)));
    Ok("  but its other folders (genres, collections) are still taken off", Bare((BaseItemDto)Run(Folder(BaseItemKind.Genre), someLibraries.Id)) && Bare((BaseItemDto)Run(Folder(BaseItemKind.BoxSet), someLibraries.Id)));
    Ok("an adult: untouched", Whole((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), adult.Id)));
    Ok("an account that can't be found: taken off (fails closed)", Bare((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), Guid.NewGuid())));
    Ok("a caller with no account: taken off", Bare((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), null)));
    Ok("an API key (an administrator in Jellyfin, an integration): untouched", Whole((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), Guid.Empty, apiKey: true)));
    Ok("  a claim that only says it isn't an API key: taken off", Bare((BaseItemDto)Run(Folder(BaseItemKind.CollectionFolder), null, apiKey: false)));
}

Console.WriteLine();
Console.WriteLine("── Which items: folder kinds ──────────────────────────────────");
{
    foreach (var kind in new[] { BaseItemKind.CollectionFolder, BaseItemKind.UserView, BaseItemKind.Folder, BaseItemKind.AggregateFolder, BaseItemKind.Genre,
        BaseItemKind.MusicGenre, BaseItemKind.BoxSet, BaseItemKind.Playlist, BaseItemKind.PlaylistsFolder, BaseItemKind.ManualPlaylistsFolder, BaseItemKind.PhotoAlbum })
    {
        Ok(kind + ": pictures taken off", Bare((BaseItemDto)Run(Folder(kind), kid.Id)));
    }
    var missingKinds = (IReadOnlyList<string>)typeof(RestrictedArtworkFilter).GetMethod("MissingKinds", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, null);
    Ok("every folder kind is one Jellyfin 12.4 has", missingKinds.Count == 0, string.Join(",", missingKinds));
    var movie = (BaseItemDto)Run(Movie(), kid.Id);
    Ok("a title keeps its own pictures (it is one the account may open: the lists are filtered)", movie.ImageTags?[ImageType.Primary] == "own" && movie.BackdropImageTags?.Single() == "ownb");
    Ok("  but not what it borrows from its library (backdrop, logo, art)", movie.ParentBackdropImageTags == null && movie.ParentBackdropItemId == null
        && movie.ParentLogoImageTag == null && movie.ParentArtImageTag == null);
    Ok("  a series' thumb it borrows stays (not a folder)", movie.ParentThumbImageTag == "seriest" && movie.ParentThumbItemId == seriesId);
    Ok("  and the borrowed pictures' blurhashes go, its own stay", !movie.ImageBlurHashes[ImageType.Backdrop].ContainsKey("libb") && movie.ImageBlurHashes[ImageType.Backdrop].ContainsKey("ownb")
        && !movie.ImageBlurHashes[ImageType.Logo].ContainsKey("libl") && movie.ImageBlurHashes[ImageType.Primary]["own"] == "AAA");
    var adultMovie = (BaseItemDto)Run(Movie(), adult.Id);
    Ok("an adult's title keeps everything", adultMovie.ParentBackdropImageTags?.Single() == "libb" && adultMovie.ParentLogoImageTag == "libl");
    var unknownParent = Movie(); unknownParent.ParentArtItemId = Guid.NewGuid();
    Ok("a parent that can't be found counts as a folder (fails closed)", ((BaseItemDto)Run(unknownParent, kid.Id)).ParentArtImageTag == null);
}

Console.WriteLine();
Console.WriteLine("── Every shape that carries items ─────────────────────────────");
{
    var q = (QueryResult<BaseItemDto>)Run(new QueryResult<BaseItemDto>(new[] { Folder(BaseItemKind.CollectionFolder), Folder(BaseItemKind.Genre), Movie() }), kid.Id);
    Ok("QueryResult<BaseItemDto> (/Items, /UserViews, /Genres)", Bare(q.Items[0]) && Bare(q.Items[1]) && q.Items[2].ImageTags != null && q.Items[2].ParentLogoImageTag == null);
    var arr = (BaseItemDto[])Run(new[] { Folder(BaseItemKind.BoxSet), Movie() }, kid.Id);
    Ok("an array (/Items/{id}/Ancestors)", Bare(arr[0]) && arr[1].ImageTags != null);
    var list = (List<BaseItemDto>)Run(new List<BaseItemDto> { Folder(BaseItemKind.Playlist) }, kid.Id);
    Ok("a list", Bare(list[0]));
    var ro = (IReadOnlyList<BaseItemDto>)Run((IReadOnlyList<BaseItemDto>)new List<BaseItemDto> { Folder(BaseItemKind.UserView) }, kid.Id);
    Ok("an IReadOnlyList (/Items/Latest)", Bare(ro[0]));

    var hints = new SearchHintResult(new[]
    {
        new SearchHint { Type = BaseItemKind.Genre, Name = "Horror", PrimaryImageTag = "g", ThumbImageTag = "gt", ThumbImageItemId = Guid.NewGuid().ToString("N"), BackdropImageTag = "gb", PrimaryImageAspectRatio = 1 },
        new SearchHint { Type = BaseItemKind.Movie, Name = "Movie", PrimaryImageTag = "m", ThumbImageTag = "lt", ThumbImageItemId = library.ToString("N"), BackdropImageTag = "lb", BackdropImageItemId = library.ToString("N") },
        new SearchHint { Type = BaseItemKind.Episode, Name = "Ep", PrimaryImageTag = "e", ThumbImageTag = "st", ThumbImageItemId = seriesId.ToString("N") },
    }, 3);
    var h = (SearchHintResult)Run(hints, kid.Id);
    var hs = h.SearchHints.ToList();
    Ok("/Search/Hints: a genre hint has no pictures", hs[0].PrimaryImageTag == null && hs[0].ThumbImageTag == null && hs[0].BackdropImageTag == null && hs[0].PrimaryImageAspectRatio == null);
    Ok("  a title's own picture stays, its library's thumb and backdrop go", hs[1].PrimaryImageTag == "m" && hs[1].ThumbImageTag == null && hs[1].BackdropImageTag == null);
    Ok("  a series' thumb stays", hs[2].ThumbImageTag == "st");
    var adultHints = (SearchHintResult)Run(new SearchHintResult(new[] { new SearchHint { Type = BaseItemKind.Genre, PrimaryImageTag = "g" } }, 1), adult.Id);
    Ok("  an adult's hints are untouched", adultHints.SearchHints.First().PrimaryImageTag == "g");

    var infos = new List<MediaBrowser.Model.Dto.ImageInfo> { new MediaBrowser.Model.Dto.ImageInfo { ImageType = ImageType.Primary, ImageTag = "p1" } };
    Run(infos, kid.Id, new() { ["itemId"] = library.ToString("N") });
    Ok("/Items/{library}/Images: the picture list is empty", infos.Count == 0);
    var movieInfos = new List<MediaBrowser.Model.Dto.ImageInfo> { new MediaBrowser.Model.Dto.ImageInfo { ImageType = ImageType.Primary, ImageTag = "own" } };
    Run(movieInfos, kid.Id, new() { ["itemId"] = movieId.ToString("N") });
    Ok("/Items/{title}/Images: kept", movieInfos.Count == 1);
    var adultInfos = new List<MediaBrowser.Model.Dto.ImageInfo> { new MediaBrowser.Model.Dto.ImageInfo { ImageType = ImageType.Primary, ImageTag = "p1" } };
    Run(adultInfos, adult.Id, new() { ["itemId"] = library.ToString("N") });
    Ok("  an adult's: kept", adultInfos.Count == 1);

    var other = Run("not items", kid.Id);
    Ok("anything else is left alone", (string)other == "not items");
}

Console.WriteLine();
Console.WriteLine("── a restricted account's library gets its level's safe picture ──");
{
    var art = new FakeArt { Enabled = true };
    art.Libraries[library] = "Movies";
    var unratedOnly = NewUser("unrated"); unratedOnly.SetPermission(PermissionKind.EnableAllFolders, true); unratedOnly.SetPreference(PreferenceKind.BlockUnratedItems, new[] { "Movie" });
    bool Safe(BaseItemDto d) => d.ImageTags?.Count == 1 && d.ImageTags[ImageType.Primary] == "hs-0123456789abcdef"
        && d.BackdropImageTags == null && d.ImageBlurHashes == null && d.PrimaryImageAspectRatio == 16.0 / 9.0;
    BaseItemDto Lib() { var d = Folder(BaseItemKind.CollectionFolder); d.Id = library; return d; }
    Ok("a rating limit: the library's tag is its level's picture (hs-<hash>, 16:9)", Safe((BaseItemDto)Run(Lib(), kid.Id, art: art)), string.Join(",", ((BaseItemDto)Run(Lib(), kid.Id, art: art)).ImageTags?.Values.ToArray() ?? new string[0]));
    Ok("blocked tags: the same (any content limit is a level)", Safe((BaseItemDto)Run(Lib(), tagged.Id, art: art)));
    Ok("only unrated blocks: the same", Safe((BaseItemDto)Run(Lib(), unratedOnly.Id, art: art)));
    Ok("the level asked for is the account's own", art.AskedLevels.Distinct().Count() == 3, string.Join(",", art.AskedLevels.Distinct()));
    Ok("an account Homestead can't find: still taken off, no safe picture (fails closed)", Bare((BaseItemDto)Run(Lib(), Guid.NewGuid(), art: art)));
    Ok("a caller with no account: taken off", Bare((BaseItemDto)Run(Lib(), null, art: art)));
    Ok("an adult: Jellyfin's picture", Whole((BaseItemDto)Run(Lib(), adult.Id, art: art)));
    Ok("only some libraries: Jellyfin's picture", Whole((BaseItemDto)Run(Lib(), someLibraries.Id, art: art)));
    Ok("other folder kinds stay taken off for a restricted account", Bare((BaseItemDto)Run(Folder(BaseItemKind.UserView), kid.Id, art: art)) && Bare((BaseItemDto)Run(Folder(BaseItemKind.Genre), kid.Id, art: art)));
    var movie = (BaseItemDto)Run(Movie(), kid.Id, art: art);
    Ok("a title's borrowed library backdrop is still taken off", movie.ParentBackdropImageTags == null);
    art.Enabled = false;
    Ok("safe artwork off (start-up check failed): taken off, as before", Bare((BaseItemDto)Run(Lib(), kid.Id, art: art)));
    art.Enabled = true; art.NoPicture = true;
    Ok("no picture at all (no collage support): taken off", Bare((BaseItemDto)Run(Lib(), kid.Id, art: art)));
    art.NoPicture = false;
    var q = (QueryResult<BaseItemDto>)Run(new QueryResult<BaseItemDto>(new[] { Lib(), Folder(BaseItemKind.Genre) }), kid.Id, art: art);
    Ok("in a list (/UserViews) too", Safe(q.Items[0]) && Bare(q.Items[1]));
}

Console.WriteLine();
Console.WriteLine("── the library picture request (ImageController) ─────");
{
    var art = new FakeArt { Enabled = true };
    art.Libraries[library] = "Movies";
    var images = DispatchProxy.Create<MediaBrowser.Controller.Drawing.IImageProcessor, ImagesProxy>();
    var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "hs-art-img-" + Guid.NewGuid().ToString("N"));
    System.IO.Directory.CreateDirectory(dir);
    art.Dir = dir;
    (int status, string file, string cache, string etag, bool passed) Get(string action, Guid item, Guid? caller, string tag = null, string ifNoneMatch = null, bool apiKey = false, ImageType type = ImageType.Primary, string controller = "Image")
    {
        var filter = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtImageFilter(users, images, NullLogger<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtImageFilter>.Instance, art);
        var claims = new List<Claim>();
        if (caller.HasValue) claims.Add(new Claim("Jellyfin-UserId", caller.Value.ToString("N")));
        if (apiKey) claims.Add(new Claim("Jellyfin-IsApiKey", "True"));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")) };
        if (ifNoneMatch != null) http.Request.Headers["If-None-Match"] = ifNoneMatch;
        var descriptor = new Microsoft.AspNetCore.Mvc.Controllers.ControllerActionDescriptor { ControllerName = controller, ActionName = action };
        var actx = new ActionContext(http, new RouteData(), descriptor);
        var args = new Dictionary<string, object> { ["itemId"] = item, ["imageType"] = type, ["tag"] = tag, ["maxWidth"] = (int?)400 };
        var ctx = new ActionExecutingContext(actx, new List<IFilterMetadata>(), args, null);
        var passed = false;
        filter.OnActionExecutionAsync(ctx, () => { passed = true; return Task.FromResult(new ActionExecutedContext(actx, new List<IFilterMetadata>(), null)); }).GetAwaiter().GetResult();
        var file = (ctx.Result as PhysicalFileResult)?.FileName;
        var status = ctx.Result is StatusCodeResult sc ? sc.StatusCode : ctx.Result is NotFoundResult ? 404 : file != null ? 200 : http.Response.StatusCode;
        return (status, file, http.Response.Headers["Cache-Control"].ToString(), http.Response.Headers["ETag"].ToString(), passed);
    }
    foreach (var action in new[] { "GetItemImage", "GetItemImageByIndex", "GetItemImage2" })
    {
        var r = Get(action, library, kid.Id, "realtag");
        Ok(action + ": a restricted caller gets its level's picture, whatever the tag", !r.passed && r.file == art.FileFor("level-" + art.LevelKeys[kid.Id]), r.file);
    }
    var lv = Get("GetItemImage", library, kid.Id);
    Ok("  sized by Jellyfin (ProcessImage), from Homestead's file", ImagesProxy.Last?.Image?.Path == art.FileFor("level-" + art.LevelKeys[kid.Id]) && ImagesProxy.Last?.MaxWidth == 400);
    Ok("  chosen by who asked, so private and revalidated", lv.cache == "private, no-cache" && lv.etag == "\"hs-" + art.HashOf("level-" + art.LevelKeys[kid.Id]) + "\"", lv.cache + " " + lv.etag);
    var tagged1 = Get("GetItemImage", library, null, "hs-" + art.HashOf("level-" + art.LevelKeys[kid.Id]));
    Ok("an hs- tag with no identity (a browser): that picture, cached for a year", !tagged1.passed && tagged1.file != null && tagged1.cache == "public, max-age=31536000, immutable", tagged1.cache);
    var nm = Get("GetItemImage", library, null, "hs-" + art.HashOf("level-" + art.LevelKeys[kid.Id]), "\"hs-" + art.HashOf("level-" + art.LevelKeys[kid.Id]) + "\"");
    Ok("  and 304 when the browser has it", nm.status == 304 && nm.file == null, nm.status.ToString());
    var unknown = Get("GetItemImage", library, null, "hs-ffffffffffffffff");
    Ok("an unknown hs- tag: the text tile", unknown.file == art.FileFor("text"));
    var bare = Get("GetItemImage", library, null);
    Ok("no tag and no identity: the text tile", bare.file == art.FileFor("text") && bare.cache == "private, no-cache");
    Ok("an account Homestead can't find: the text tile", Get("GetItemImage", library, Guid.NewGuid()).file == art.FileFor("text"));
    Ok("an adult: Jellyfin answers", Get("GetItemImage", library, adult.Id, "realtag").passed);
    Ok("only some libraries: Jellyfin answers", Get("GetItemImage", library, someLibraries.Id, "realtag").passed);
    Ok("an API key: Jellyfin answers", Get("GetItemImage", library, null, null, apiKey: true).passed);
    Ok("Jellyfin's own tag with no identity: Jellyfin answers", Get("GetItemImage", library, null, "realtag").passed);
    // Jellyfin never checks a tag, so any made-up one got the real collage.
    var madeUp = Get("GetItemImage", library, null, "1");
    Ok("a made-up tag with no identity: the text tile, never Jellyfin's picture", !madeUp.passed && madeUp.file == art.FileFor("text"), madeUp.file);
    Ok("  in every route", !Get("GetItemImage2", library, null, "1").passed && !Get("GetItemImageByIndex", library, null, "1").passed);
    Ok("  and a library's other picture types: none (404)", Get("GetItemImage", library, null, "1", type: ImageType.Backdrop) is var bd && bd.status == 404 && !bd.passed);
    Ok("  Jellyfin's real backdrop tag still gets Jellyfin's backdrop", Get("GetItemImage", library, null, "realtag", type: ImageType.Backdrop).passed);
    Ok("a title, not a library: Jellyfin answers", Get("GetItemImage", movieId, kid.Id).passed);
    Ok("another controller's action: untouched", Get("GetItemImage", library, kid.Id, controller: "Items").passed);
    Ok("a library's other picture types for a restricted caller: none (404)", Get("GetItemImage", library, kid.Id, type: ImageType.Backdrop).status == 404);
    art.NoPicture = true;
    Ok("no picture can be made: 404 (a blank tile), never Jellyfin's", Get("GetItemImage", library, kid.Id) is var np && np.status == 404 && !np.passed);
    art.NoPicture = false;
    ImagesProxy.Throw = true;
    var failed = Get("GetItemImage", library, null, "hs-" + art.HashOf("level-" + art.LevelKeys[kid.Id]));
    Ok("a picture that can't be sent: 404, and not cached (no year-long headers on a failure)",
        failed.status == 404 && failed.cache != "public, max-age=31536000, immutable" && string.IsNullOrEmpty(failed.etag), failed.cache + " " + failed.etag);
    ImagesProxy.Throw = false;
    // Jellyfin answers 404 for a library the account can't see; so does Homestead.
    art.Hidden.Add(library);
    var hidden = Get("GetItemImage", library, kid.Id, "realtag");
    Ok("a restricted account asking for a library it can't see: 404, as Jellyfin answers", hidden.status == 404 && !hidden.passed && hidden.file == null, hidden.status.ToString());
    Ok("  with an hs- tag too", Get("GetItemImage", library, kid.Id, "hs-0123456789abcdef") is var hh && hh.status == 404 && !hh.passed);
    Ok("  an adult who can't see it: Jellyfin answers (its own 404)", Get("GetItemImage", library, adult.Id, "realtag").passed);
    art.Hidden.Clear();
    Ok("  a library it can see: its level's picture", Get("GetItemImage", library, kid.Id).file == art.FileFor("level-" + art.LevelKeys[kid.Id]));
    art.Throw = true;
    Ok("the library lookup fails: 404, never Jellyfin's picture", Get("GetItemImage", library, null, "1") is var th && th.status == 404 && !th.passed);
    art.Throw = false;
    art.Enabled = false;
    Ok("safe artwork off: Jellyfin answers, as before", Get("GetItemImage", library, kid.Id).passed);
    Ok("  but an hs- address handed out before gets 404, not Jellyfin's picture", Get("GetItemImage", library, null, "hs-0123456789abcdef") is var off && off.status == 404 && !off.passed);
    try { System.IO.Directory.Delete(dir, true); } catch { }
}

Console.WriteLine();
Console.WriteLine("── Jellyfin's real tag, by picture type and index (SafeArtHost) ──");
{
    var lib2 = Guid.NewGuid();
    var folder = new CollectionFolder { Id = lib2 };
    folder.ImageInfos = new[]
    {
        new ItemImageInfo { Type = ImageType.Primary, Path = "/m/primary.png" },
        new ItemImageInfo { Type = ImageType.Backdrop, Path = "/m/backdrop0.jpg" },
        new ItemImageInfo { Type = ImageType.Backdrop, Path = "/m/backdrop1.jpg" },
    };
    world.Items[lib2] = folder;
    var host = new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtHost(libraryManager, users,
        DispatchProxy.Create<MediaBrowser.Controller.Drawing.IImageProcessor, ImagesProxy>(), NullLogger<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtHost>.Instance);
    var src = (Jellyfin.Plugin.Homestead.LibraryArt.ISafeArtSource)host;
    Ok("the Primary's own tag matches", src.IsJellyfinTag(lib2, ImageType.Primary, 0, "tag:/m/primary.png"));
    Ok("the Primary's tag sent for the Backdrop doesn't", !src.IsJellyfinTag(lib2, ImageType.Backdrop, 0, "tag:/m/primary.png"));
    Ok("index 0's tag sent for index 1 doesn't", !src.IsJellyfinTag(lib2, ImageType.Backdrop, 1, "tag:/m/backdrop0.jpg") && src.IsJellyfinTag(lib2, ImageType.Backdrop, 1, "tag:/m/backdrop1.jpg"));
    Ok("a picture the item doesn't have: no match", !src.IsJellyfinTag(lib2, ImageType.Logo, 0, "tag:/m/primary.png"));
    Ok("an empty tag: no match", !src.IsJellyfinTag(lib2, ImageType.Primary, 0, ""));
}

Console.WriteLine();
var reg = System.IO.File.ReadAllText(System.IO.Path.Combine(RepoRoot(), "Configuration", "PluginServiceRegistrator.cs"));
Ok("the filter is registered with MVC", reg.Contains("Filters.Add<RestrictedArtworkFilter>()"));
Ok("the image filter and the safe-artwork host are registered", reg.Contains("Filters.Add<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtImageFilter>()") && reg.Contains("AddSingleton<Jellyfin.Plugin.Homestead.LibraryArt.SafeArtHost>()"));
var check = typeof(Jellyfin.Plugin.Homestead.LibraryArt.SafeArtImageFilter).GetMethod("CheckImageRoutes", BindingFlags.NonPublic | BindingFlags.Static);
Ok("the start-up check fails closed when Jellyfin's ImageController isn't there (no hs- tags)", check != null && check.Invoke(null, null) is string reason && reason.Length > 0);

Console.WriteLine();
Console.WriteLine(pass + " passed, " + fails.Count + " failed");
return fails.Count == 0 ? 0 : 1;

static string RepoRoot()
{
    var d = AppContext.BaseDirectory;
    while (d != null && !System.IO.File.Exists(System.IO.Path.Combine(d, "Jellyfin.Plugin.Homestead.csproj")))
        d = System.IO.Path.GetDirectoryName(d.TrimEnd(System.IO.Path.DirectorySeparatorChar));
    return d;
}

public class World
{
    public Dictionary<Guid, User> Users = new();
    public Dictionary<Guid, string> Kinds = new();
    public Dictionary<Guid, BaseItem> Items = new();
    public static T Create<T>(World w) where T : class
    {
        var p = DispatchProxy.Create<T, WorldProxy>();
        ((WorldProxy)(object)p).W = w;
        return p;
    }
}

public class WorldProxy : DispatchProxy
{
    public World W;
    protected override object Invoke(MethodInfo m, object[] args)
    {
        switch (m.Name)
        {
            case "GetUserById":
                return W.Users.TryGetValue((Guid)args[0], out var u) ? u : null;
            case "GetItemById" when args.Length == 1 && args[0] is Guid id:
                if (W.Items.TryGetValue(id, out var preset)) return preset;
                if (!W.Kinds.TryGetValue(id, out var kind)) return null;
                BaseItem item = kind switch
                {
                    "CollectionFolder" => new CollectionFolder(),
                    "Series" => new MediaBrowser.Controller.Entities.TV.Series(),
                    _ => new MediaBrowser.Controller.Entities.Movies.Movie(),
                };
                item.Id = id;
                return item;
        }
        var t = m.ReturnType;
        if (t == typeof(void)) return null;
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
}

internal class FakeArt : Jellyfin.Plugin.Homestead.LibraryArt.ISafeArtSource
{
    public bool Enabled { get; set; }
    public bool NoPicture;
    public bool Throw;
    public bool IsJellyfinTag(Guid itemId, ImageType type, int index, string tag) => tag == "realtag";
    public HashSet<Guid> Hidden = new();
    public bool CanSee(Guid libraryId, User user) => !Hidden.Contains(libraryId);
    public string Dir;
    public Dictionary<Guid, string> Libraries = new();
    public Dictionary<Guid, string> LevelKeys = new();
    public List<string> AskedLevels = new();
    public string HashOf(string name) => name == "text" ? "eeeeeeeeeeeeeeee" : "0123456789abcdef";
    public string FileFor(string name) => System.IO.Path.Combine(Dir ?? "/tmp", name + ".png");
    public string LevelOf(User user)
    {
        var key = Jellyfin.Plugin.Homestead.LibraryArt.SafeArtLevels.KeyOf(user);
        if (key != null) LevelKeys[user.Id] = key;
        return key;
    }
    public Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary Library(Guid itemId)
        => Throw ? throw new InvalidOperationException("db") : Libraries.TryGetValue(itemId, out var n) ? new Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary { Id = itemId, Name = n, CollectionType = "movies" } : null;
    Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry Entry(Guid lib, string name)
    {
        if (NoPicture) return null;
        if (Dir != null) System.IO.File.WriteAllText(FileFor(name), name);
        return new Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry { LibraryId = lib, Level = name, Hash = HashOf(name), Text = name == "text" };
    }
    public Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry ForLevel(Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary lib, string level) { AskedLevels.Add(level); return Entry(lib.Id, "level-" + level); }
    public Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry ByHash(string hash) => hash == "0123456789abcdef" ? Entry(Libraries.Keys.First(), "level-" + LevelKeys.Values.First()) : null;
    public Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry Text(Jellyfin.Plugin.Homestead.LibraryArt.ArtLibrary lib) => Entry(lib.Id, "text");
    public string FileOf(Jellyfin.Plugin.Homestead.LibraryArt.SafeArtEntry e) => FileFor(e.Level);
}

public class ImagesProxy : DispatchProxy
{
    public static MediaBrowser.Controller.Drawing.ImageProcessingOptions Last;
    public static bool Throw;
    protected override object Invoke(MethodInfo m, object[] args)
    {
        if (m.Name == "ProcessImage")
        {
            if (Throw) throw new System.IO.IOException("gone");
            Last = (MediaBrowser.Controller.Drawing.ImageProcessingOptions)args[0];
            return Task.FromResult<(string, string, DateTime)>((Last.Image.Path, "image/png", new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc)));
        }
        if (m.Name == "GetImageCacheTag" && args.Length == 2 && args[1] is MediaBrowser.Controller.Entities.ItemImageInfo info) return "tag:" + info.Path;
        var t = m.ReturnType;
        if (t == typeof(void)) return null;
        return t.IsValueType ? Activator.CreateInstance(t) : null;
    }
}
