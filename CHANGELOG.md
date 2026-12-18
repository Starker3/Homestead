# Changelog

## Homestead 1.1.23 (2026-12-18)

**Changed**

- No behaviour change: comments and docs tidied for the public release.

## Homestead 1.1.22 (2026-12-16)

**Fixed**

- **The household PIN's limit on wrong guesses held for the household only.** A profile's wrong
  guesses at the household PIN now count separately from its own PIN. Only a right household PIN
  or a household-PIN reset starts the count again. Opening a profile, or a PIN skipped on the home
  network, no longer restarts a count. All of a household's profiles together get 20 wrong
  household-PIN tries a day. Wrong PINs and refusals for too many are written to the server log
  (never the PIN).
- **A profile's age limit or libraries could be removed by mistake.** An age limit Homestead can't
  read is refused instead of being taken as "no limit". A library list that names no library the
  main account has is refused instead of leaving the profile with none.
- **Importing settings could turn off profiles for good.** An import shows what it would do first,
  settings included. Turning off, changing or bringing back a profile, or changing a setting,
  needs a confirmation of exactly what was shown. A dated copy of the configuration is saved
  before anything changes. An import can't make an administrator, or another household's main
  account, a profile, and only takes PINs stored the current way.
- **Jellyfin's own plugin-configuration save could remove every profile.** That route no longer
  changes anything of Homestead's.

**New**

- **Partial profile updates.** `POST update-partial` takes the same body as `/update`, and fields
  left out stay as they are. `/list` and `/preferences` say `supportsPartialUpdate`.
  `allLibraries: true` and `maxParentalRating: "none"` spell out "every library" and "no limit".
- **Bringing back a turned-off profile.** A profile an import turned off comes back when an
  import brings its row back (one that was already turned off stays off). The settings page's new "Retired profiles" list has a Bring back
  button for one whose row is there, and says why when it isn't.
- **Saved copies.** The settings page lists the dated copies saved before each import, with the
  time, size and how many households and profiles each holds. Restore… shows what it would
  change first, then imports it the same way an import file is imported.

**Changed**

- **The list of turned-off (retired) profiles can shrink.** It used to only grow. It shrinks
  only when an administrator brings a profile back, by import or with the new route.
- **Jellyfin's `POST /Plugins/{id}/Configuration` is ignored** (and logged). An administrator's
  script that changed Homestead's settings or profile rows through it no longer can. Use
  Homestead's settings page, its routes or the import. No Homestead page used it.
- **Importing a file with old-style PIN hashes is refused.** Export it again from a server running
  1.1.22 or later first.

## Homestead 1.1.21 (2026-12-14)

**Fixed**

- **Importing settings could remove every profile.** An export from the settings page couldn't be
  read back (Jellyfin writes ids without dashes), and a file that couldn't be read was taken as
  empty: every profile was dropped and turned off. An export now imports back unchanged; a file
  that can't be read, or that would remove every profile, is refused and nothing changes.

**Changed**

- **A household keeps its PIN.** The household PIN approves changes to profiles, so it
  can be changed but no longer removed: the main account's Edit Profile has no Clear PIN, and
  the settings page has no Reset PIN for a main account. A forgotten household PIN is reset with
  "Forgot the PIN?" (the main account's password and a new PIN). Profiles' own PINs can still be
  cleared. A household that has no PIN today keeps working as before. Importing a settings
  file keeps each household's PIN when the file has none for it.

## Homestead 1.1.20 (2026-12-14)

**New**

- **Safe library pictures for age-limited profiles.** A profile with an age limit,
  or with blocked or allowed tags, sees a library picture made only from a title it may open,
  with the library's name on it, in Jellyfin's own style. Profiles with the same limits share
  one picture per library. Under 18 only rated titles are used; at 18 and over a rated title
  first, then an unrated one; never a collection. With no suitable title, the library's name
  on a dark background. Music, playlist and collection libraries always show the name.
  Pictures are remade after a library scan when one is missing, more than 7 days old or no
  longer suitable, and weekly ("Homestead: safe library pictures" in Scheduled Tasks).
- **Settings page → Library pictures:** each library's picture for each level and the title it
  came from, Remake (one library or all), and Never use this title.

**Changed**

- **Accounts limited only by which libraries they see** get Jellyfin's library pictures again.
  Their other folder pictures (genres, collections) stay hidden.
- **Household PIN reset**: a successful reset clears the wrong-PIN limits for the
  main account from every address, and the resetting profile's own allowance. Before, the new
  PIN could be refused at once with "Too many wrong PINs".
- **"Forgot the PIN?"** is on every household-PIN prompt on the web, the main account's own tile
  included. The reset dialog uses the apps' wording: "<main>'s password", "The password <main>
  uses to sign in to Jellyfin.", "New household PIN", "New household PIN again", "Reset PIN".

## Homestead 1.1.19 (2026-12-13)

**Changed**

- **Add profile and Manage Profiles always check the household PIN** when the main account has
  one, also on the home network with its PIN skipped there. Before, Add profile could fail with
  "That isn't the household PIN." without having asked for it.
- **A built-in avatar is opaque**, so a profile that has one never keeps the "no background"
  setting, whichever app set it.

## Homestead 1.1.18 (2026-12-12)

**Changed**

- **A profile's colour follows its avatar, as in the apps.** Create and Edit Profile no longer
  have the colour swatches or the "No background" box. A built-in cartoon brings its own
  colour, a profile with no picture gets the default, and an uploaded picture keeps the
  profile's colour. Cut-out pictures are still recognised by themselves.
- **Homestead keeps a built-in avatar's colour.** Whenever a profile's picture is one of the
  built-in avatars, its colour is that avatar's own background, whatever app set it, including
  from the Settings menu. Existing profiles with a built-in avatar get their picture's colour
  once, on the first start of 1.1.18.
- **"Avatar" everywhere a profile's picture is chosen**: the form's label, and the Settings
  menu's "Choose avatar" or "Change avatar".
- **The letter on a coloured avatar is dark or white, whichever reads**, on Who's Watching,
  the PIN screen, the Settings menu, Jellyfin's header button and the forms. White on the
  default blue was hard to read.
- **The picture button reads "Choose avatar" or "Change avatar"**, and the avatar dialog opens
  at its top.
- **Homestead's own look uses the apps' indigo** for buttons, and their lighter indigo for
  accent text.

## Homestead 1.1.17 (2026-12-12)

**Changed**

- **Create Profile asks for the age limit, the profile type and the libraries.** Nothing is
  chosen for you any more. The libraries are "All libraries" or "Selected libraries", and the
  list of libraries only shows under Selected, which needs at least one ticked. Create says
  what's still missing and moves to it. A choice with only one allowed option, such as the age
  limit of a main account that has a low limit itself, shows it as already chosen. Edit Profile
  is unchanged.
- **"Maximum rating" is called "Age limit"**, as in the apps.
- **A new profile can't be created with no libraries.** Selected libraries with none ticked is
  refused ("Choose at least one library.").

## Homestead 1.1.16 (2026-12-09)

**Changed**

- **The web main-account lock covers every browser-based app.**

## Homestead 1.1.15 (2026-12-09)

Includes everything in 1.1.14, which was built but never installed: servers go from 1.1.10 (or
1.1.13) to 1.1.15.

**Changed**

- **Done after Change Kids' settings** still goes back to the session that opened it without the
  household PIN, and the lock comes back by itself a short time later.

## Homestead 1.1.14 (2026-12-09, not released)

**Changed**

- **The web main-account lock is stronger.** The household PIN unlocks it for a short time,
  however much it's used, and some actions stay locked even then.
- **Settings page saves keep the locks.** Saving Homestead's settings page no longer drops them.

## Homestead 1.1.13 (2026-12-08)

Fixes to 1.1.12's main-account lock, found testing it end to end before it was installed
anywhere but the test server. Servers go from 1.1.10 to 1.1.13.

**Fixed**

- **Manage Profiles from a Full profile's session.** Opening a profile to edit it failed with
  "Failed to load profile details" after the household PIN.
- **Reopening Manage Profiles from a profile asks for the household PIN again,** instead of
  opening without it and then failing.
- **Done after Change Kids' settings, opened from a Full profile, lands on Edit Profile,** as it
  does from the main account.

## Homestead 1.1.12 (2026-12-08)

Includes everything in 1.1.11, which was built but never installed: servers go straight from
1.1.10 to 1.1.12.

**Fixed**

- **Messages say "household PIN" and "main account".** A wrong household PIN said "Invalid
  Master PIN code."; the server and the administrator's page no longer say "master" anywhere.
- **Searching for a title with "login" in it no longer signs you out.** An address that merely
  contained "login" or "selectserver" was taken for Jellyfin's sign-in page, and the next reload
  signed the household out of the browser.
- **Error messages show as sentences.** Some showed as raw text in quotes, such as
  `"Choose the profile\u0027s devices…"`.

## Homestead 1.1.11 (2026-12-08, not released)

**Changed**

- **On the web, the main account's session is locked while a profile is in use.** The browser
  keeps the main account's session so Who's Watching can switch, as the Starkfin apps do. Now,
  once a profile is opened, the server only lets that session list the profiles, switch to one
  (with its PIN) and sign out. Typing the household PIN on Who's Watching unlocks it for Manage
  Profiles, and it locks again when the profile is back in use. Copying it out of the browser
  no longer gives anyone the main account.

## Homestead 1.1.10 (2026-12-08)

Security fixes from a review before Homestead is published.

**Changed**

- **Who's Watching on start, and Who's Watching after 4 hours away, show on every page** but
  signing in and choosing a server. A link straight to a page, or an address with certain
  words in it, used to skip them.
- **Pictures are uploads or avatars.** A picture can no longer be a link to another site,
  which every device in the household then fetched. A link saved by an older version is
  removed, and the profile shows its letter until a new picture is chosen.
- **A profile's allowed devices are the household's own.** A device another household uses
  can't be added, and the device list shows only the household's devices.
- **Resetting the household PIN with a wrong password no longer counts toward Jellyfin's
  account lockout,** which could turn the main account and every profile off. Homestead
  still allows 5 tries in 15 minutes.
- **A Full profile's wrong household PINs come out of its own allowance,** so they can't stop
  the main account's PIN for the day.
- **The emergency disable code works from the home network** even after too many wrong
  codes from outside.
- **Samsung Tizen:** the Homestead loader loads Homestead only after the app has signed in,
  only from that server, and never over plain http from outside your home network.
- **Extra menu items** shows each item's plugin and key under its name.
- **Change Kids' settings** no longer keeps a second copy of the session to return to in the
  browser.

**Fixed**

- What a profile's form may hold is limited (devices, tags, libraries, names, pictures), so
  no account can grow the server's Homestead settings file without bound.
- Administrator pages answer "not allowed" (403) instead of "signed out" (401) to accounts
  that aren't administrators.

## Homestead 1.1.9 (2026-12-08)

**Fixed**

- **The avatar you pick when Homestead first asks is saved.** On the web, picking an avatar in
  "Pick an avatar" and pressing Done kept the letter instead.
- **Extra menu items learnt before Homestead 1.1.7 are kept on upgrade.** 1.1.7 and 1.1.8
  removed them when they first started; they're now counted as seen at the upgrade.
- **No more "too many requests" errors from menu items in the browser console.** The web tells
  the server about plugin menu items only when something is new or changed, and after the
  server says too many, it waits quietly for 10 minutes.

## Homestead 1.1.8 (2026-12-08)

**Fixed**

- **Jellyfin's user menu opens on Switch profile at once,** and stays there until you press a
  key or click in the menu, with a custom theme such as ElegantFin too. In Firefox it could
  still show Profile for a moment after opening.

## Homestead 1.1.7 (2026-12-08)

**Fixed**

- **An allowed plugin tab shows in the side menu too.** A home tab allowed for a Restricted
  profile in Extra menu items (Custom Tabs, for example) showed in the header but stayed hidden
  in the side menu.
- **Jellyfin's own home link** (the logo and server name in the header) is no longer taken for
  a plugin's item: 1.1.5 offered it in Extra menu items and hid it from Restricted profiles.
- **Jellyfin's user menu opens on Switch profile in Firefox,** where it could still open on
  Profile.

**Changed**

- **Extra menu items lists only what was seen in the last 30 days,** and each item has a
  Forget button for one whose plugin is gone. The server removes items no browser has seen for
  90 days. An item a profile is allowed stays allowed when it's no longer listed.
- The Settings row "Switcher Style" is now "Who's Watching on start", and says only what's left
  to choose: whether Who's Watching opens when you start the app.

## Homestead 1.1.6 (2026-12-08)

**Changed**

- Internal clean-up. Nothing you can see changes.

## Homestead 1.1.5 (2026-12-08)

**Fixed**

- **Jellyfin's user menu opens on Switch profile,** as 1.1.3 meant it to.
- **Plugin tabs** (Custom Tabs, and anything else a plugin adds to the header, the side menu or
  the home tabs) are hidden from Restricted profiles unless allowed in Extra menu items, which now
  lists them. Typing a hidden tab's address goes back to home.
- **Quick Connect works for an account in no household** once it has set a household PIN.
- **Deleting a user in Dashboard › Users** removes its Homestead profiles at once; a deleted main
  account's profiles are turned off, as the orphan clean-up did.
- Three errors in the browser console: an account in no household couldn't share the menu items
  it sees, changing a profile's settings tried to and was refused, and Sign Out could end the
  main account's session twice.

**Changed**

- The `switcherLocation` field of `/preferences` is deprecated: always `menu`, and ignored
  when sent. The settings page no longer has the hidden choice.
- The settings page's pre-release notice links to Homestead's own issues page.

## Homestead 1.1.4 (2026-12-08)

**Fixed**

- **Done, after changing a profile's settings,** sometimes stayed on the home screen instead of
  opening that profile's Edit Profile, when the browser's first request for the profile list
  was cut off while Jellyfin was starting. It now tries again, and a request that doesn't get
  through no longer makes the browser forget the household's main account.

## Homestead 1.1.3 (2026-12-08)

Versions have three parts from this release: a fix bumps the third, a feature the second.
Jellyfin's plugin list shows them as 1.1.3.0. The 1.1.2.x releases keep their names.

**Fixed**

- **Restricted profiles lost Jellyfin Enhanced's quality tags** on title pages: the tag lookup
  is a read sent as a POST and was refused. It's allowed now, and only that.
- **A reload with Who's Watching open** (from Switch profile) came back as the startup screen,
  with no Cancel. Escape now closes Who's Watching as Cancel does.
- **Errors in the browser console:** a profile no longer asks for an administrator's list, and
  picking the main account's own tile no longer signs out a session twice.
- **A profile with no picture** shows its letter on its colour on Jellyfin's user button, as on
  Settings, instead of a generic person.

**Changed**

- **Extra menu items lists what any of the household's browsers has seen,** not only this one.
- **"household PIN"** everywhere, in every language, instead of "Master PIN".
- **Jellyfin's user menu opens on Switch profile.**

## Homestead 1.1.2.5 (2026-12-08)

**Changed**

- **Done, after changing a profile's settings, goes straight back** to the account that opened
  them, on that profile's Edit Profile page in Manage Profiles, with no Who's Watching and no
  PIN. The first Save there asks for the household PIN once. If that account's session has
  ended, Who's Watching opens, as before.

## Homestead 1.1.2.4 (2026-12-08)

**Fixed**

- **Switch profile disappeared from a Restricted profile's user menu** when the profile was
  allowed an item another plugin adds there. Homestead took its own Switch profile for another
  plugin's item and hid it.
- **Extra menu items listed Homestead's own Switch profile** as an item to allow. It no longer
  does, and one saved before is ignored.
- **An account outside any household couldn't set its picture** on the web: Choose a picture, the
  Profile page's picture, the first-use step and Add profile's suggested cartoon were refused.
  Any account that isn't an administrator may start a household, so it can now. An administrator
  outside a household is still refused.
- **The bar shown while changing a profile's settings covered Jellyfin's header.** It now sits
  above the header, which moves down with the page, so back, home, search and the user menu
  stay usable.

## Homestead 1.1.2.3 (2026-12-08)

**Fixed**

- **No Homestead section on Settings after a reload** (live in 1.1.2.1 and 1.1.2.2). A page
  load that landed on Settings rather than home never asked the server for the account's
  preferences, or for the household list when the browser held none. An administrator outside
  a household lost the "Profiles" note after a refresh; a main account whose browser held no
  list (its storage cleared, or an administrator signed in earlier on the same page) had no
  picture or Switch profile there until it signed out and in. Both are asked for on any page now.
- **Edit Profile's Cancel and Save card looked cut off** at the bottom of the form. It's a
  whole card now, with rounded corners and space under it, both while it stays in view and at
  the end of the form.

## Homestead 1.1.2.2 (2026-12-08)

**Fixed**

- **Who's Watching didn't appear** for a household's main account that signed in on a page
  where an administrator had just signed out (live in 1.1.2.1). What Homestead learnt for one
  account (its preferences, the administrator decisions) carried over to the next one signed
  in on the same page. Now a change of account drops all of it.

**Changed**

- **Switch profile is one click from the profile button:** the first item of Jellyfin's user
  menu, above Profile and Settings, for a household's main account, its Full profiles, and a
  Restricted profile that gets the menu. It looks like the menu's own items in any theme and
  is reached with the arrow keys. Jellyfin's items are all still there, unchanged; Homestead
  adds its own item the way Jellyfin Enhanced adds its own. The menu page's Switch profile
  stays. Not shown to an account outside a household, an administrator outside one, or a
  "Change Kids' settings" session.

## Homestead 1.1.2.1 (2026-12-08)

**Fixed**

- **Sign out, Quick Connect and the Dashboard were out of reach** for household main accounts,
  Full profiles and administrators since 1.1.1. Homestead made Jellyfin's user button open the
  menu page, but in Jellyfin 12.4's current layout those items are only in the button's own
  dropdown (Jellyfin hides them on the menu page). The user button now opens Jellyfin's
  dropdown for everyone but a Restricted profile; its Settings item leads to the menu page,
  where Homestead's picture, name, Choose a picture and Switch profile are. A Restricted
  profile's button still opens the menu page.
- **Everything in the user dropdown stays,** other plugins' items included, for everyone but a
  Restricted profile. For a Restricted profile, Extra menu items now also lists what plugins
  put in the user dropdown (Jellyfin Enhanced's, for example); a profile allowed one of those
  gets the dropdown, showing only Settings and its allowed items.

- An administrator account outside a household could see a "Switch profile" row on Jellyfin's
  menu page that did nothing, when the browser still held a household list from before (for
  example from when that account had a profile). Its menu page now shows only the "Profiles"
  note. An administrator main account is shown as a household account only once the server
  has said it is one, and anything a list from before drew is taken away.

## Homestead 1.1.2 (2026-12-08)

Includes 1.1.1.1 (the crash fix, administrator accounts) and 1.1.1.2 (no folder pictures for
accounts with content restrictions).

**Added**

- **Restricted profiles can request through Seerr** (an administrator's setting on Homestead's
  settings page, shown only with Jellyfin Enhanced installed; off by default). On, a Restricted
  profile may send a request through Jellyfin Enhanced's Seerr proxy, and nothing else through
  it. The Starkfin apps then offer it requesting, filtered by its age rating; the web still
  hides Seerr from it. Consider turning off auto-approve for the children's Seerr users.

- **Forgot the household PIN?** Under every household PIN pad on the web. The household's
  main account's password, typed now, and a new PIN twice reset it; no need to ask the
  server's administrator. Jellyfin checks the password (a wrong one counts towards the
  account's sign-in lockout), Homestead counts every try (5 in 15 minutes) and logs it. A
  Restricted profile or a "Change Kids' settings" session can't. The apps use the same route,
  `household-pin/reset`.
- **After an upgrade,** Homestead's caches in the browser (the household list, the look, the
  library artwork) start again rather than being read as another build wrote them. Nobody is
  signed out.
- An API key (Home Assistant, Seerr's library sync), which Jellyfin treats as an
  administrator, gets folder pictures again; 1.1.1.2 left them out for any caller without an
  account.
- **Extra menu items.** In Edit Profile for a Restricted profile, the main account (or a Full
  profile) chooses which of the items other plugins add to Jellyfin's menu page and side menu
  that profile may see, such as Jellyfin Enhanced's Bookmarks. Off by default. Showing an item
  doesn't let the profile change anything its plugin isn't allowed to change, and the form
  says so by each item. Seerr's entries stay hidden.
## Homestead 1.1.1.2 (2026-12-08)

**Fixed (child safety)**

- **Folder pictures for accounts with content restrictions.** Jellyfin makes a library's
  tile picture (and a genre's, a collection's, a playlist's) from what's inside it, the same
  picture for every account, so it can show titles a child's account can't open. For any
  account with content restrictions (a rating limit, blocked or allowed tags, unrated items
  blocked, or only some libraries), Homestead now leaves those pictures out of what the
  server sends, in every app: the tile shows the folder's icon and name instead. A title's
  own poster is unchanged, and so is everything for adults. This works per request, so a
  library scan or a refresh can't bring a picture back. Apps that fetch a library's picture
  without being told it has one, and pictures an app cached before this release, aren't
  covered.

## Homestead 1.1.1.1 (2026-12-07)

**Fixed**

- **Jellyfin's "Unexpected Application Error" page** ("can't access property classList …
  querySelector(…) is null"), which 1.1.1.0 could cause. Homestead painted its picture on
  Jellyfin's user button by replacing what was inside it, and that part of the page belongs to
  Jellyfin's React code; when Jellyfin next updated the button, the page could fail. The
  picture is now drawn with a style on the button, and nothing Jellyfin draws is replaced,
  moved or removed.

**Changed**

- **Administrator accounts can't have profiles**, as in the Starkfin apps: a profile is
  entered by switching from its main account, so an administrator's rights would pass to its
  profiles. One that isn't already a household's main account gets no Who's Watching, Add
  profile or Manage Profiles on the web; its menu page says "Administrator accounts can't have profiles. Sign in with the account that will be the household's main account.", and `/create`
  refuses it with the same words (`403`, `administrator-not-household`). An administrator
  that already has profiles keeps them, and Manage Profiles shows it the same line. The
  README and the settings page (Accounts & Profiles) say so too.
- A "Change Kids' settings" session can't control anyone else's sessions.

## Homestead 1.1.1 (2026-12-07)

**Changed**

- **One profile button.** Jellyfin's own button at the top right is the profile button. It shows the profile's picture and opens
  Jellyfin's menu page, where Homestead adds the picture, the profile's name, **Choose a
  picture** (the same picker as Manage Profiles) and **Switch profile**.
- **One picture everywhere.** A built-in avatar chosen in Homestead or an app is also the
  account's Jellyfin picture, byte for byte, unless the account has its own photo there.
  Profiles that chose one before 1.1.1 get it at start-up. The choice is also written where the
  Starkfin apps read it (the profile's synced avatar), so a picture the main account chooses
  for a profile shows on that profile's own devices too. Who's Watching shows the main
  account's Jellyfin picture when Homestead has none for it.
- **Profile names, not account names.** The menu page, the Profile page and the profile
  button show "Kids", never the hidden account's name.
- **The Profile page's Add Image** opens the picker.
- **A Restricted profile uses only what's allowed**, on the server, in every app:
  - Jellyfin's own features as in the Starkfin apps: playback, watched, favourites, resume
    points, its subtitle, audio and auto-play-next-episode settings, its picture and the
    remote control of its own sessions (an iPhone as the remote for a TV on the same profile)
    are allowed; display and Home settings, its password, Quick Connect, playlists, SyncPlay
    and the rest are refused. An app that saves the whole settings object has only those
    fields saved, and gets no error for the others.
  - Any other plugin is read-only for it, unless an administrator allows that plugin under
    **Restricted profiles and plugins** on Homestead's settings page (off by default, a
    plugin installed later included). A request through Jellyfin Enhanced's Seerr proxy is
    refused this way.
  - A refusal is `403` with `{"error":"restricted-profile","message":"Ask the main account to
    change this."}`, so an app can say it calmly, and the log names the plugin and the route.
  - Its menu shows only its picture, name and Choose a picture, Switch profile, its PIN
    (On or Off, read only), Subtitles and Playback (audio language only). Items plugins add
    are hidden, and so are Jellyfin Enhanced's "?" shortcut and its section of the navigation
    drawer. There is no Sign out, as in the apps: Switch profile is the way out.
  - Jellyfin's SyncPlay button and Jellyfin Enhanced's Seerr parts (Discover, Seerr results in
    search, request buttons) are hidden from it.
  - **Only a profile marked Restricted is Restricted.** A profile with no type (made before
    1.1.0, or by an app that doesn't send one) is Full, as it was before 1.1.0. 1.1.0 treated
    those as Restricted.

**Added**

- **Change Kids' settings.** On a Restricted profile's page in Manage Profiles, the main
  account or a Full profile, with the household PIN, opens Jellyfin's settings as that
  profile, plugins' user settings included, under a bar "Changing Kids' settings · Done".
  The session ends on Done, after 15 minutes unused, after an hour in any case, or when the
  browser closes. The profile's own sessions stay Restricted.
- `me/picture` also takes a built-in avatar by id (`AvatarLibraryId`).
- **Choose a picture on first use.** The first time a profile with no picture is opened on the
  web (or the main account signs in), the picker opens once with a cartoon no one else in the
  household uses preselected: **Done**, or **Keep my letter**. A profile whose picture is
  already a built-in avatar, or its own photo, isn't asked. Add profile preselects a cartoon the
  same way. `me/first-avatar` and `me/avatar-suggestion` are new.

## Homestead 1.1.0 (2026-12-07)

**Changed**

- **The screens look like Starkfin**, our Apple TV and iPhone app. Who's Watching has round
  profile pictures on the page background, with the household's name under the title, a
  ring and a slight lift on hover and keyboard focus, a lock badge on a profile with a PIN,
  and "Signed in" under the profile in use.
- **Add profile** is a round "+" at the end of the row on Who's Watching as well as in
  Manage Profiles, for the main account only. From Who's Watching it asks the main
  account's PIN first when there is one, as Manage Profiles does.
- **The PIN pad** shows the profile's picture, four dots and round digit keys. Typing, a
  remote's number keys and paste still work.
- **Manage Profiles** uses the same round grid, with a pencil badge on each picture.
- **The create and edit forms** keep every field, laid out in rounded panels with round
  colour swatches and pill buttons. The pop-ups (confirm, alert, prompt, picture, emergency
  code) use the same panels and buttons, and the header switcher is a round avatar button.
- **Manage Profiles is readable.** The button was grey text on an almost clear fill.
- **The PIN pads unlock at the 4th digit**, as in the Starkfin apps, with the same request
  Unlock sends. Nothing more is taken while it is checked; a wrong PIN clears the dots and
  shows the error. Unlock stays, and an older, longer PIN pasted or filled in at once still
  goes through it.
- **The built-in avatars are Starkfin's 48 cartoons**, in five groups (Animals, Fantasy,
  Space, Nature, Food), the same set and order as in the Starkfin apps, replacing the thirty
  Fluent Emoji. Sunrise is still served for profiles that already have it, but no longer
  offered. "Choose a picture" opens a dialog with the groups under headings, Surprise me and
  Done. A profile that
  picks one gets the Starkfin apps' PNG byte for byte. The setting is now "Include
  Starkfin's built-in avatars". They are Starkfin artwork, not MIT licensed: see
  ARTWORK.md. Profiles that already chose one of the old pictures keep it.

**Added**

- **Match Jellyfin.** Homestead's screens take the background the Jellyfin theme painted,
  derive their panels from it, switch to dark text on a light theme such as Jellyfin's
  Light, and use the theme's accent. An accent that can't be read on the background is
  lightened or darkened until it can. When the background can't be read, the screens use
  the Starkfin look (navy and indigo).
- **"Always use the Starkfin look"**, a new administrator setting, off by default. When on,
  every Homestead screen uses the Starkfin look whatever Jellyfin's theme.
- Text meets WCAG 2.2 AA (4.5:1) and focus rings and control edges 3:1 in every look;
  reduced motion turns off the lift and the slide-in.
- **Profile types.** Each profile is **Full** or **Restricted**, as in the Starkfin apps,
  set by the main account in the profile form (behind the household PIN) and returned by
  `/list`. New profiles and profiles from before 1.1.0 are Restricted; the main account is
  always Full. A Restricted profile sees only its own Profile, Playback and Subtitles pages
  in Jellyfin's settings.
- **Quick Connect for Full profiles.** `POST /plugins/homestead/quickconnect/authorize`: the
  main account or a Full profile approves a code for itself with the household PIN, through
  Homestead's own dialog on Jellyfin's Quick Connect page. Restricted profiles can't
  (`restricted-profile`), Jellyfin's own approval stays refused for profiles, and the new
  device's sign-in stands once, on a device the profile is allowed on. 10 approvals in 10
  minutes.
- **Switching works as in the apps.** Once the main account has signed in on a browser,
  its session is kept there, and from a profile Who's Watching offers every profile again
  (each with its PIN, the main account with the household PIN). It's signed out at
  Jellyfin's sign-in screen.
- **Profiles don't see Jellyfin's password section.**
- **As in the apps:** Who's Watching comes back after 4 hours away (never while something
  is playing); from a profile, only a Full profile is offered Manage Profiles and Add
  profile; the main account sets a household PIN first if it needs one for Quick Connect.
- **A member's own picture.** `GET` and `POST /plugins/homestead/me/picture`: a
  household profile, or a main account, reads and sets its own picture with its own token
  and no household PIN. Nothing else on the profile can change there, and no other
  profile can be named. Same picture rules as `/update`; 20 changes in 10 minutes.

**Security**

- **A profile being created can't be signed in to.** Jellyfin saves a new account before
  Homestead can give it a password. Its temporary `homestead_tmp_` name is now refused at
  every sign-in, Quick Connect and password route, before and after Jellyfin runs, with or
  without households, and the new profile is signed out everywhere once it is saved.
- **Turning off a main account turns off its profiles.** They are signed out at once, any
  request with a profile's token is refused (`403`, `main-account-disabled`), and Quick
  Connect stops for them, until the main account is turned back on.
- **Devices:** only a household's own accounts are recorded; names and clients are cut to
  64 characters; at most 200 devices per household (the least recently seen go); `/list` is
  limited to 120 reads a minute per account; the write throttle's memory no longer grows.
 
- **Picture addresses carry a secret.** `/image/{id}` and `/library-art/…` are served only
  with the random 128-bit key in the address Homestead hands out (`?k=`); an id alone, which
  any account can list, is `404`. Existing profiles get their keys at start-up. The Starkfin
  apps use the address as given and need no change.
- **Moving an account off Bonfire's PIN provider** gives an account with no password a random
  one, in the same write, and logs it.
- **Every route uses Jellyfin's authorization policy**, except the seven that must work
  without a sign-in (the script, its translations, pictures, library artwork, avatar
  pictures and the emergency disable code). Picture, artwork and import requests are
  limited to 16 MB.
- **`/verify-pin`** checks who is asking before the device rule, as `/switch` does.
- **A `DeviceId` header alone no longer adds a household to another household's device**,
  and merging devices only changes the merging household's profiles.
- **The emergency disable code** is limited per IPv6 /64 and to 20 attempts an hour for the
  whole server.
- **Uploads** must be exactly PNG, JPEG, GIF or WebP, with that format's own file signature;
  pictures are served with `X-Content-Type-Options: nosniff`.
- **An imported avatar library** keeps only ids Homestead makes (12 hex characters).
- **The main account's own settings warn when it is an administrator**, because the browser
  keeps its sign-in for switching; docs/security.md says so, and that members' devices fetch
  picture links from other servers.

## Homestead 1.0.5 (2026-11-24)

**Added**

- **The PIN for a held play on the phone.** When a TV on Who's Watching holds a phone's
  Play until its profile's PIN is typed, the TV tells Homestead which PIN it waits for, and
  the phone can find it and type the household PIN or the profile's own PIN there. Two new
  routes under `/plugins/homestead/remote/`; the rest is the TV profile switch's (1.0.4). A
  PIN only the TV can check is never taken on the phone. Same wrong-PIN limits as everywhere.
- **Profiles follow their main account's audio settings.** "Play default audio track
  regardless of language" and "Preferred audio language" are copied from the main account to
  its profiles every five minutes, unless a profile changed its own. New profiles start with
  the main account's values.

## Homestead 1.0.4 (2026-11-21)

**Added**

- **Switching a TV to your profile.** When the household remote refuses a Play because
  the TV's profile can't watch the title, the household's main account can ask that TV to
  switch to the main account's own profile, through five new routes under
  `/plugins/homestead/remote/`. The TV confirms every step with Homestead. If the TV needs the
  household PIN, it can be typed on the TV or on the phone, with the same wrong-PIN limits as
  everywhere else. Requests last a minute and are kept in memory only.
- **The household remote passes quality.** `SetMaxStreamingBitrate` is relayed, so the phone
  can change a TV's streaming quality.

## Homestead 1.0.3 (2026-11-21)

**Added**

- **The household remote.** A household's main account can list the TVs signed in to its
  own profiles (and its own), play on them, and control them (pause, seek, stop, next and
  previous, audio and subtitle tracks, volume), through four new routes under
  `/plugins/homestead/remote/`. No Jellyfin setting changes: "Allow remote control of other
  users" stays off. A profile can't use the routes (`403`); its app keeps controlling its own
  TVs through Jellyfin. A profile with its own PIN stays private: its TVs aren't listed or
  controllable through the remote. Other households' TVs answer as if they don't exist, a Play
  of anything the TV's profile can't see is refused, and both list reads and commands are rate
  limited.

## Homestead 1.0.2 (2026-11-16)

**Security**

- A profile with an age limit below R18 (a rating score under 18 after it is held to
  the main account's) blocks unrated items of every type, as an account limited in
  Dashboard → Users does. Before, a profile limited to G still saw unrated films and series,
  because it only ever had its main account's unrated blocks. Applied when a profile is
  created or saved and on every switch or sign-in, so existing profiles are fixed the next
  time they're opened. Removing the limit, or raising it to 18 or more, removes the block
  again; the main account's own blocks always stay.

## Homestead 1.0.1 (2026-11-15)

**Security**

- Skipping a PIN on the local network is now an administrator-only server setting
  (`AllowLanPinBypass`), off by default. Behind a reverse proxy without Known proxies every
  request looks local, so a household's own bypass could skip its PIN for anyone. While off,
  nothing skips a PIN, `list` reports the effective (false) bypass value, and the web forms
  disable the toggle. Existing configurations load with it off.

## Homestead 1.0.0 (2026-11-15)

The first Homestead release.

**Security**

- Only the main account opens profiles; a profile's token can only reopen itself.
- A PIN alone never gives a session.
- A profile's account always gets a strong random password; creation fails closed.
- Jellyfin 12.4 / .NET 10 only, with its own plugin id and no auto-update.
- A household profile account never signs in on its own: sign-in by name, Quick
  Connect, password changes and resets (administrators too) and forgot-password are refused.
- New PINs are exactly four digits.
- Profile names only have to be unique inside their household, the hidden username
  never causes a refusal, and `GET /plugins/homestead/admin/mappings` accepts a Jellyfin API
  key (read-only) for Home Assistant.
