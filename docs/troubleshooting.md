# Troubleshooting

## The switcher doesn't appear

### Restart the server

Jellyfin can't unload a plugin. After you install or update Homestead, the old version
keeps running until the server process restarts. The settings page shows both the version
that's running and the one that's installed, so you can see when this is the problem.

On Docker, the dashboard's **Restart** button often doesn't restart the process. Restart
the container instead.

Installing on a running server can also make the settings page report that the script
failed, while the switcher keeps working. A restart fixes that too.

### No script tag in `index.html` is normal

Homestead never edits `index.html`. It adds its script as the page is served, so nothing is
written to disk and nothing needs redoing after a Jellyfin update. (Until 1.1.19 there were
legacy modes that edited the file; 1.1.19 removes them and takes out any tags they left.)

To check it's working, open **Dashboard → Plugins → Homestead → Advanced → Client Script**.
It shows how many pages it has served.

### It works in a browser but not in an app

Homestead can only appear in apps that load the web client from your server. Apps that
ship their own copy never see it. See [Apps](clients.md) for which apps
work and how.

Parental controls still apply in every app, because the server enforces them.

## Samsung Tizen

The Tizen app builds the web client into its `.wgt` package instead of loading yours.
Add the **Homestead loader** to the package once, and it loads Homestead from your server
each time the app starts. Plugin updates then reach the TV without another rebuild.

1. Get the package's files: the `.wgt` you build, or the one Apps2Samsung prepares.
2. Copy [`Web/tizen/homestead-loader.js`](../Web/tizen/homestead-loader.js) into its `www/` folder.
3. In `www/index.html`, add this line just before `</body>`:

   ```html
   <script src="homestead-loader.js"></script>
   ```

4. If you added Homestead the old way, remove the `<script>` tag for `profiles.js` and the
   copied file. The loader stays out of the way while the old copy is there.
5. Install the package as usual.

If nothing appears, open the app's web inspector and look for a message starting with
`Homestead loader:`.

Since Homestead 1.1.10 the loader waits until the app has signed in, and loads Homestead only
from that server. Over plain `http` it loads only from an address on your home network (a
private address, a `.local`, `.lan` or `.home` name, or a name with no dot); a server reached
over `http` from the internet gets no Homestead, and the inspector says so. Use `https` for
such a server. See [Security](security.md).

## A profile's library access keeps reverting

Each profile keeps its own library list and re-applies it when someone enters the
profile. That's what restores a profile after Jellyfin resets a user's settings.

Adding or removing a library in **Dashboard → Users** sticks from 1.7.2: the profile's
list follows it. Two exceptions:

- A profile set to every library (nothing ticked in **Edit Profile → Libraries**) always
  gets every library its main account has. Tick the ones it should have instead.
- On a profile not entered since the upgrade, a removal made before its first sign-in
  comes back once. Remove it again.

A profile can never get a library its main account doesn't have.

## I can't use the interface or reach the settings page

Set an **emergency disable code** before you need it, under
**Dashboard → Plugins → Homestead → Advanced**. Entering it on any Homestead screen, or
pressing `Ctrl+Shift+B`, turns Homestead off until Jellyfin restarts.

If Homestead's script doesn't load at all, the code can't run. Restart Jellyfin or delete
the plugin folder. See [Limitations](limitations.md) for what the code
does and doesn't unlock.

## Where do I get avatars?

Homestead includes Starkfin's built-in cartoon avatars, the same as in the Starkfin
apps. You can turn them off with **Include Starkfin's built-in avatars** under
**Dashboard → Plugins → Homestead → Avatar Library**. Profiles already using one keep it.

Film and TV characters aren't included, because they belong to their studios. Add your
own on the same page:

- **Upload a folder** from the computer you're on.
- **Import from folder** copies from a path on the server, such as `/config/avatars` on
  Docker. Easier for a large set.

JPEG, PNG, WebP and GIF all work. Pictures are cropped and resized when added. Turn on
**Only allow avatars from this library** to make profiles choose from your set instead
of uploading their own.

## A profile's picture shows only its letter

Since 1.1.0 a picture's address carries a key (`?k=` in the address), and the picture is
only served with it. Homestead adds the key to every profile at start-up, and the apps use
the address Homestead gives them. A picture address saved somewhere else before the
upgrade, such as a bookmark or a script, no longer works: read it again from `/list`.

## A profile gets "Ask the main account to change this."

It is a Restricted profile (1.1.1). It can watch, mark watched, keep favourites and change
its own subtitles, audio language and picture; anything else it would change is refused, in
Jellyfin and in other plugins. To change its other settings, open its page in Manage
Profiles and choose **Change {name}'s settings**. To let Restricted profiles make changes
through one plugin, turn it on under **Dashboard → Plugins → Homestead → Restricted profiles
and plugins**. To let the profile change everything itself, make it Full.

## A profile can't do anything and is signed out

Check whether its main account is turned off under **Dashboard → Users**. A turned-off main
account turns its profiles off too (1.1.0): they are signed out and refused until it is
turned back on.

## Reporting a problem

Report it on this repository, not to Bonfire's, and
include:

- the Homestead version, and and how you installed it
- your Jellyfin version, and how it's installed (Docker, package, Windows)
- the browser, app or TV model
- what **Advanced → Client Script** says
- whether the server has been restarted since installing or updating
