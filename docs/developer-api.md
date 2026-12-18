# Homestead API

| | |
| --- | --- |
| Plugin ID | `68bb3508-b0de-4bd6-891d-af10bcb96bbf` |
| Base path | `/plugins/homestead` |
| Server | Jellyfin 12.4 only (Homestead) |

Bodies are JSON unless stated otherwise, and fields are returned camelCase. The API exists
for Homestead's own client. It's documented because other people build against it too.

## Contents

- [All routes](#all-routes)
- [Authentication](#authentication)
- [Errors](#errors)
- [Rate limits](#rate-limits)
- [Stability](#stability)
- [Profiles](#profiles)
- [Sign-in from other apps](#sign-in-from-other-apps)
- [Client script](#client-script)
- [Translations](#translations)
- [Images](#images)
- [Library artwork (removed)](#library-artwork-removed)
- [Devices](#devices)
- [Household remote](#household-remote)
- [Preferences](#preferences)
- [Avatar library](#avatar-library)
- [Emergency disable](#emergency-disable)
- [Admin](#admin)

## All routes

All 70 endpoints. **Auth** is what each one enforces: `user` means any signed-in account,
`anon` means no token at all. `tests/js/apidocs.js` checks this table against the code.

| Route | Auth | Purpose |
| --- | --- | --- |
| `GET /plugins/homestead/list` | user | Profiles the caller can switch to. |
| `GET /plugins/homestead/libraries` | user | Libraries the caller can give a profile. |
| `GET /plugins/homestead/ratings` | user | The rating limits a profile can be given. |
| `POST /plugins/homestead/create` | user | Create a profile. |
| `POST /plugins/homestead/update` | user | Change a profile. |
| `POST /plugins/homestead/update-partial` | user | Change a profile: only the fields sent (Homestead 1.1.22). |
| `POST /plugins/homestead/delete` | user | Delete a profile and its account. |
| `GET /plugins/homestead/me/picture` | user | The caller's own picture. Any account but an administrator outside a household. |
| `POST /plugins/homestead/me/picture` | user | Set the caller's own picture, without the household PIN. Any account but an administrator outside a household. |
| `GET /plugins/homestead/me/avatar-suggestion` | user | A built-in avatar to preselect, one no one else in the household uses. Any account but an administrator outside a household. |
| `POST /plugins/homestead/me/first-avatar` | user | The first-use avatar step: whether to ask the caller to choose a picture. Any account but an administrator outside a household. |
| `POST /plugins/homestead/quickconnect/authorize` | user | Approve a Quick Connect code for yourself, with the household PIN. The main account or a Full profile. |
| `POST /plugins/homestead/manage/start` | user | Open a session to change a Restricted profile's settings, with the household PIN. The main account or a Full profile. |
| `GET /plugins/homestead/manage/state` | user | Whether the caller's session is one of those, and whose. |
| `POST /plugins/homestead/manage/end` | user | End the caller's managed session and sign its token out (Done). |
| `GET /plugins/homestead/household-pin/reset` | user | Whether the caller may reset the household PIN with the main account's password, and that account's name. |
| `POST /plugins/homestead/household-pin/reset` | user | Reset a forgotten household PIN with the main account's password. The main account or a Full profile. |
| `GET /plugins/homestead/household/plugins` | user | The installed plugins and whether Restricted profiles may make changes through each. The main account or a Full profile. |
| `GET /plugins/homestead/household/menu-items` | user | The plugin menu items the household's browsers have seen, for Extra menu items. The main account or a Full profile. |
| `POST /plugins/homestead/household/menu-items` | user | Add the plugin menu items this browser sees to the household's list. The main account or a Full profile. |
| `POST /plugins/homestead/household/menu-items/forget` | user | Take one item off the household's list (Edit Profile's Forget). The main account or a Full profile. |
| `POST /plugins/homestead/switch` | user | Switch to a profile and get its token. Main account; a profile only to itself. |
| `POST /plugins/homestead/verify-pin` | user | Check a PIN without switching. Main account; a profile only its own. |
| `POST /plugins/homestead/lock` | user | Lock the web main-account session this request is made with again (a profile is back in use). |
| `GET /plugins/homestead/profiles.js` | anon | The client script. |
| `GET /plugins/homestead/i18n/{locale}` | anon | One translation. |
| `GET /plugins/homestead/image/{profileId}` | anon | A profile picture. |
| `GET /plugins/homestead/remote/sessions` | user | The household's TVs a remote can control. Main account only. |
| `POST /plugins/homestead/remote/sessions/{sessionId}/play` | user | Play on one of them. Main account only. |
| `POST /plugins/homestead/remote/sessions/{sessionId}/playstate` | user | Pause, seek, stop and the rest. Main account only. |
| `POST /plugins/homestead/remote/sessions/{sessionId}/command` | user | Audio and subtitle tracks, volume, mute, quality. Main account only. |
| `POST /plugins/homestead/remote/sessions/{sessionId}/switch` | user | Ask one of them to switch to your profile. Main account only. |
| `GET /plugins/homestead/remote/switch/{requestId}` | user | A switch request or held play, for the TV it's for or the account that asked (a held play: its profile or main account). |
| `POST /plugins/homestead/remote/switch/{requestId}/state` | user | The TV says where it is. |
| `POST /plugins/homestead/remote/switch/{requestId}/pin` | user | The PIN, typed on the phone. Main account only for a switch; a held play's profile or main account. |
| `POST /plugins/homestead/remote/switch/{requestId}/redeem` | user | The TV uses the phone's approval. |
| `POST /plugins/homestead/remote/held-play` | user | A TV on Who's Watching holds a Play for a PIN. |
| `GET /plugins/homestead/remote/sessions/{sessionId}/held-play` | user | The phone finds a TV's held play: its profile or that profile's main account. |
| `GET /plugins/homestead/preferences` | user | Switcher preferences. |
| `POST /plugins/homestead/preferences` | user | Change them. |
| `GET /plugins/homestead/avatars` | user | The avatar library. |
| `GET /plugins/homestead/avatars/{id}` | anon | One avatar image. |
| `POST /plugins/homestead/admin/avatars` | admin | Add an avatar. |
| `DELETE /plugins/homestead/admin/avatars/{id}` | admin | Remove an avatar. |
| `GET /plugins/homestead/admin/avatars/scan` | admin | List pictures in a server folder. |
| `GET /plugins/homestead/admin/avatars/scan/file` | admin | Read one of them. |
| `POST /plugins/homestead/panic` | anon | Emergency disable. |
| `GET /plugins/homestead/panic-state` | anon | Whether Homestead is disabled. |
| `GET /plugins/homestead/admin/panic-status` | admin | Whether a code is set. |
| `POST /plugins/homestead/admin/panic-code` | admin | Set or clear the code. |
| `POST /plugins/homestead/admin/settings` | admin | Server-wide settings. |
| `GET /plugins/homestead/admin/mappings` | admin or API key | Every profile, plus script status. |
| `POST /plugins/homestead/admin/reset-pin` | admin | Clear a profile's PIN (not a main account's). |
| `POST /plugins/homestead/admin/cleanup-orphans` | admin | Remove records for deleted users. |
| `GET /plugins/homestead/admin/sessions` | admin | Live sessions by household. |
| `POST /plugins/homestead/admin/sessions/sign-out` | admin | Sign one device out. |
| `GET /plugins/homestead/admin/library-art` | admin | Safe library pictures: each library's picture per level and its source title. |
| `POST /plugins/homestead/admin/library-art/regenerate` | admin | Remake one library's safe pictures, or all of them. |
| `POST /plugins/homestead/admin/library-art/skip` | admin | Never use a title in safe library pictures, or use it again. |
| `GET /plugins/homestead/admin/config/export` | admin | Export the configuration. |
| `POST /plugins/homestead/admin/config/import` | admin | Import a configuration (`?dryRun=true` to see what it would do; `?confirm=true` to retire, change or bring back profiles). |
| `GET /plugins/homestead/admin/backups` | admin | The saved copies of the configuration, newest first (Homestead 1.1.22). |
| `POST /plugins/homestead/admin/backups/{name}/restore` | admin | Restore a saved copy through the import (`?dryRun=true`, `?confirm=true`; Homestead 1.1.22). |
| `GET /plugins/homestead/admin/retired` | admin | Retired profile accounts, and whether each can be brought back (Homestead 1.1.22). |
| `POST /plugins/homestead/admin/retired/{profileUserId}/bring-back` | admin | Bring back a retired profile whose row is present (Homestead 1.1.22). |
| `POST /plugins/homestead/admin/retry-injection` | admin | Retry writing the script tag. |
| `POST /plugins/homestead/admin/set-profile-limit` | admin | One account's profile limit. |
| `GET /plugins/homestead/admin/audit-logs` | admin | The switch log. |
| `GET /plugins/homestead/admin/restricted-plugins` | admin | Every installed plugin and whether Restricted profiles may make changes through it. |
| `POST /plugins/homestead/admin/restricted-plugins` | admin | Allow or stop Restricted profiles making changes through one plugin. |

## Authentication

Send Jellyfin's usual header. Manage profiles with the main account's token; after a
switch, use the token it returns.

```http
Authorization: MediaBrowser Client="<Client>", Device="<Device>", DeviceId="<DeviceId>", Version="<Version>", Token="<token>"
```

Six routes are reachable without a token, because they're needed before anyone signs in.

| Endpoint | Why it is anonymous |
| --- | --- |
| `GET /profiles.js` | Loaded by the sign-in page. |
| `GET /i18n/{locale}` | Fetched by that script before sign-in. |
| `GET /image/{profileId}` | Pictures on the profile screen, which is shown before sign-in. |
| `GET /avatars/{id}` | Same. |
| `POST /panic` | Has to work when Homestead is what's blocking the interface. Rate limited. |
| `GET /panic-state` | Says only whether Homestead is disabled. |

`/image` answers only with the picture key Homestead puts in the address
it hands out (`?k=`, 32 hex characters; Homestead 1.1.0): a wrong or missing key is `404`.
An account id alone isn't enough, since any signed-in account can list ids through
`/Users`. Use the address exactly as `/list` and `me/picture` give it,
query string included; don't build it from the id.

Every other route is under Jellyfin's default authorization policy (Homestead 1.1.0): a
token for an account that isn't turned off and may sign in from where it is, or an API key.
Each route also checks who the caller is. A new route is signed-in only unless it is marked
`[AllowAnonymous]`.

## Errors

| Code | Meaning |
| --- | --- |
| `200` | Done, including when there was nothing to change. |
| `202` | Accepted: the household remote's switch request was sent to the TV. |
| `204` | Done; nothing to return (the household remote's relays and switch steps). |
| `400` | Refused. The body says why. |
| `401` | No valid token, or not allowed. |
| `403` | Refused by a Homestead rule. See [Refusal header](#refusal-header-homestead). Homestead 1.1.10: also an administrator route called by an account that isn't an administrator (it was `401`). |
| `404` | Unknown profile, image or library, or an image address without its key. For the household remote, a TV that doesn't exist or isn't in your household (the same answer for both). For a switch request, one that doesn't exist, has been replaced or forgotten, or isn't yours to see (the same answer for all). |
| `409` | A switch request in the wrong state for that step, run out, or for a TV already on your profile. The body says which. |
| `413` | A request body too large: Homestead 1.1.10, over the picture budget on `/create`, `/update`, `me/picture` (and library artwork before 1.1.19) (about twice the base64 of the picture size limit: 5.6 MB at the standard 2 MB); over 16 MB on the import and the avatar library. |
| `429` | Rate limited. See below. |
| `500` | A bug. The body is Jellyfin's. |
| `503` | A translation could not be read, or the household remote couldn't deliver a command to the TV. Try again. |

**Error bodies are plain text, not JSON.** Read the body as text and show it to the user;
it's written for them.

```
HTTP/1.1 400 Bad Request
Content-Type: text/plain; charset=utf-8

Invalid PIN code.
```

## Rate limits

Attempts are counted before they're checked, so parallel requests can't slip past. A
correct attempt resets the count. A refused request returns `429`.

| Limiter | Applies to | Attempts | Window | Counted per |
| --- | --- | --- | --- | --- |
| PIN | `POST /switch`, `POST /verify-pin`, `POST /remote/switch/{requestId}/pin` | 5 | 15 minutes | address and profile |
| household PIN reset | `POST /household-pin/reset` | 5 | 15 minutes | household (every attempt) |
| PIN, per account | every PIN check: the routes above, the main account's PIN on edits, and a PIN typed into another app's sign-in | 5 wrong, and 20 wrong per day; a right PIN starts both counts again | 15 minutes, 24 hours | account, all addresses and routes (a household profile's guesses at the household PIN have their own count, Homestead 1.1.22) |
| panic | `POST /panic` | 5 | 60 minutes | address (an IPv6 address by its /64) |
| panic, server | `POST /panic` | 20 | 60 minutes | the whole server |
| list | `GET /list` | 120 | 1 minute | account, all devices |
| remote reads | `GET /remote/sessions`, `GET /remote/switch/{requestId}` | 240 | 1 minute | account, all devices |
| remote commands | `POST /remote/sessions/{sessionId}/play`, `/playstate`, `/command`, `/switch`, and `POST /remote/switch/{requestId}/state`, `/pin`, `/redeem` | 60 | 1 minute | account, all devices |
| own picture | `POST /me/picture` | 20 | 10 minutes | account, all devices |
| menu items | `POST /household/menu-items` | 30 | 10 minutes | account, all devices |
| forget a menu item | `POST /household/menu-items/forget` | 30 | 10 minutes | account, all devices |
| Quick Connect | `POST /quickconnect/authorize` | 10 | 10 minutes | account, all devices |

A guess the 15-minute limit refused doesn't count against the day. A client PIN that hits its limit gets Jellyfin's usual `Invalid username or password`. A
main account's real password keeps working.

The two remote limiters, the list limiter and the own-picture limiter count every request, not only refused ones: they bound a stolen token, they aren't a lock.

## Stability

- Fields documented here keep their type and meaning within a major version.
- Ignore fields you don't recognise. New ones arrive in minor releases.
- Don't rely on field order.
- Routes aren't removed within a major version. One being retired is marked deprecated
  here first.
- Optional request fields that you leave out keep their stored value, unless the field
  says otherwise.

---

## Profiles

### `GET /plugins/homestead/list`

**Authorisation:** signed-in user.

The caller's own household: the main account, then its profiles. Homestead: linked
households are never listed, and a profile's token gets the same list read-only (names and
pictures for the picker). Opening any of them needs the main account's token.

Reading it notes the calling device against the household (for the allowed-devices picker),
for a household's own accounts only. 120 reads a minute per account, then `429`.

```json
[
  {
    "profileUserId": "8e3cdfa5-79a8-4bb9-bd9a-0e96b7dc974a",
    "profileName": "John",
    "avatarInitial": "J",
    "avatarColor": "#00A4DC",
    "transparentAvatar": false,
    "requiresPin": true,
    "hasPin": true,
    "isMaster": true,
    "lockoutMinutes": 10,
    "maxSubProfiles": 5,
    "bypassPinOnLocalNetwork": false,
    "isHomestead": false,
    "profileImage": null,
    "masterUserId": "8e3cdfa5-79a8-4bb9-bd9a-0e96b7dc974a"
  }
]
```

| Field | Type | Description |
| --- | --- | --- |
| `profileUserId` | GUID | The profile's Jellyfin user id. |
| `profileName` | string | Display name. |
| `avatarInitial` | string | One letter for a picture-less avatar. |
| `avatarColor` | string | Hex colour behind the avatar. |
| `transparentAvatar` | boolean | Don't paint `avatarColor` behind the picture. |
| `requiresPin` | boolean | Ask for a PIN before switching **now**. False on the home network only when the server's `allowLanPinBypass` setting is on and the profile's own bypass is set. |
| `hasPin` | boolean | A PIN is set. Use this, not `requiresPin`, to show PIN state in a form. |
| `isMaster` | boolean | This is the main account. |
| `isAdministrator` | boolean | Main accounts only. The account is a Jellyfin administrator. For warnings, not for access checks. |
| `lockoutMinutes` | integer | Minutes of inactivity before the profile locks. `0` is never. |
| `maxSubProfiles` | integer | Main accounts only. How many profiles it may have. |
| `enabledFolders` | GUID[] | Profiles only. The libraries it was given. |
| `allLibraries` | boolean | Profiles only. It was saved with no library ticked, so it follows the main account's libraries, including ones added later. |
| `blockedTags` | string[] | The profile's own blocked tags. The main account's are added when it's opened. |
| `allowedTags` | string[] | The profile's own allowed tags. Empty means no allow-list. |
| `allowedMenuItems` | string[] | Homestead 1.1.2: for a Restricted profile, the keys of the plugin menu items it may see on the web (see [Extra menu items](#extra-menu-items)). Sent to its main account and to the profile itself; empty for anyone else. |
| `bypassPinOnLocalNetwork` | boolean | The **effective** bypass: the profile's stored flag AND the server's `allowLanPinBypass` setting, so always `false` while that is off. |
| `lanPinBypassAllowed` | boolean | The server's `allowLanPinBypass` setting, so a client can disable its bypass toggle. |
| `isHomestead` | boolean | Always `false` in the Homestead: other households are never listed. |
| `canOpen` | boolean | Homestead: whether `/switch` would open this tile for the caller. For the main account's token, every tile. For a profile's token, only its own tile; every other tile needs the main account. |
| `profileImage` | string | `/plugins/homestead/image/{id}?k=…&v=…` (use it as given; see [Images](#images)), a built-in or library avatar's address, or null (Homestead 1.1.10: never an `http(s)` link). Homestead 1.1.1: for the main account with no Homestead picture, its Jellyfin picture, `/Users/{id}/Images/Primary?tag=…`. |
| `profileType` | string | `Full` or `Restricted` (Homestead 1.1.0), as the Starkfin apps type a profile: Full can change settings and manage other profiles; Restricted only its own subtitles, audio and picture. A main account is always `Full`. Only an explicit `Restricted` restricts: a profile with no type (saved before 1.1.0, or created without one) is `Full` (Homestead 1.1.1; 1.1.0 read it as `Restricted`). |
| `masterUserId` | GUID | The main account it belongs to. |
| `supportsPartialUpdate` | boolean | Homestead 1.1.22: `true` on every row when the server has [`update-partial`](#post-pluginshomesteadupdate-partial). A server without the field doesn't: send the full form to `/update`. |

`enabledFolders` and the tag lists are filled in for the main account's
own view only. PINs are stored hashed and never returned.

### `POST /plugins/homestead/switch`

**Authorisation:** signed-in user (Homestead):

- **The main account** may open itself and any profile in its own household.
- **A profile's token** may only reopen **itself**, with its own PIN if it has one. Any
  other target is refused with `403` and `X-Homestead-Refusal: main-account-required`,
  whatever PIN is sent, before any PIN is checked.
- **Any other household** is refused with `401` "Unauthorized profile switch attempt." (on
  `/verify-pin`, "Unauthorized profile PIN verification."). To tell that from a refused sign-in,
  read `/list` with the same token: a `401` there means sign in again; rows without the target
  mean it isn't in this household.)

```json
{ "profileId": "a90f11cb-42a1-432d-94bb-97cc2d42ef8b", "pin": "1234" }
```

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `profileId` | GUID | Yes | The profile to switch to. |
| `pin` | string | When `requiresPin` | The profile's PIN. |

Response:

```json
{
  "activeProfileToken": "7ef4a378297b470183b0b3e6cda7670e",
  "jellyfinUserId": "a90f11cb-42a1-432d-94bb-97cc2d42ef8b"
}
```

| Field | Type | Description |
| --- | --- | --- |
| `activeProfileToken` | string | A Jellyfin token for the profile. |
| `jellyfinUserId` | GUID | The profile's user id. |

Before the token is made, the main account's restrictions are applied to the profile again:
libraries, rating, tags, schedules, bitrate and the rest. Language and subtitle settings
are left alone; they belong to the profile once it exists. The same thing happens when a
profile signs in on another app.

Errors:

- `400`: wrong PIN, not allowed on this device, an account turned off in
  Dashboard → Users, or no session could be made (device not allowed, or too many
  sessions).
- `401`: the caller's own token is invalid, or the target isn't theirs to open. A `401`
  never means the target failed, so a client can treat it as "sign the caller in again".
- `403`: refused by the Homestead rules. Read `X-Homestead-Refusal` (see
  [Refusal header](#refusal-header-homestead-build)).
- `404`: the profile doesn't exist.
- `429`: too many wrong PINs.

### `POST /plugins/homestead/verify-pin`

**Authorisation:** signed-in user, with the same rules as `/switch` (Homestead). A
profile's token may check only its own PIN; any other target gets `403` with
`X-Homestead-Refusal: main-account-required` before any PIN is checked.

Checks a profile's PIN without switching.

```json
{ "profileId": "a90f11cb-42a1-432d-94bb-97cc2d42ef8b", "pin": "1234" }
```

Returns `200` when it's correct. Errors: `400` wrong PIN, `401`, `403` (see
[Refusal header](#refusal-header-homestead-build)), `429`. Who may ask is checked first, as on
`/switch`. (Until 1.1.19 a profile's device rule was checked too; device limits are removed.)

`"household": true` (Homestead 1.1.19), with the caller's own main account as `profileId`: the
household PIN, checked as `/create`, `/update` and `/delete` check it, with no home-network
bypass and under the household PIN's allowance; a wrong PIN is `400` "That isn't the household
PIN.". Without it, a PIN the home-network bypass skips is answered `200` whatever was sent.

Homestead 1.1.11: the main account's own PIN, checked with a main-account session the web
locked, unlocks that session for a short time (see
[The web main-account lock](#the-web-main-account-lock)).

### The web main-account lock

Homestead 1.1.11. On the web, the main account's session stays in the browser while a profile is
in use, so Who's Watching can switch. Once the main account opens a profile from a web session,
the server locks that session. A locked session may:

- `GET /list`, `POST /switch` (with the target's PIN where one is set), `POST /verify-pin`,
  `POST /lock`, `GET` and `POST /household-pin/reset` (the main account's password), and sign
  out (`POST /Sessions/Logout`).

Everything else, Jellyfin's routes and Homestead's, is `403` with `X-Homestead-Refusal:
main-session-locked`. `verify-pin` with the household PIN unlocks it for a short time, and so
does Done in "Change <name>'s settings" (`manage/end`) for the session that opened it. A few
routes that make new sessions stay refused even then. `/switch` to the main account itself
(with its PIN) starts a new session and drops the old one. The lock is kept on the server and
goes when the session signs out or ends.

### `POST /plugins/homestead/lock`

**Authorisation:** signed-in user. Homestead 1.1.11.

Locks the session the request is made with again: the web sends it when a profile is the session
in use again (Who's Watching closed, a page loaded) after the household PIN unlocked it. For a
session the lock doesn't apply to, nothing happens. Returns `204`.

### Refusal header (Homestead)

Every `403` from the Homestead rules carries `X-Homestead-Refusal`, so an app can tell the
cases apart. The body is a sentence for the user.

| Value | Meaning | What the app should do |
| --- | --- | --- |
| `main-account-required` | The caller is a profile, and only the main account may do this (open another profile or the main account, verify its PIN, read the household's devices or Homestead status, leave or end a Homestead, use the household remote). | Ask for the **main account's password**, sign it in, and retry with its token. |
| `profile-limits` | Household remote: the TV's profile can't see one of the items in a Play, or may not play media at all. Nothing was sent to the TV. | Say so ("Den's profile can't play that"). Don't retry. |
| `restricted-profile` | [`quickconnect/authorize`](#post-pluginshomesteadquickconnectauthorize): the caller is a Restricted profile. | Say only a Full profile or the main account can approve it. |
| `not-in-household` | [`me/picture`](#get-pluginshomesteadmepicture): the caller is an administrator outside a household, a retired profile, or a profile two main accounts claim (Homestead 1.1.2.4; before, any account in no household). | Show the message. Don't sign anyone out. |
| `restricted-profile` (any route) | Homestead 1.1.1: a Restricted profile asked to change something it may not (see [Restricted profiles](#restricted-profiles)). Body: `{"error":"restricted-profile","message":"Ask the main account to change this."}`. | Show the message. Don't sign anyone out. |
| `manage-not-allowed` | [`manage/start`](#post-pluginshomesteadmanagestart): the caller isn't the main account or a Full profile, or the profile isn't Restricted. | Show the message. |
| `pin-reset-not-allowed` | [`household-pin/reset`](#post-pluginshomesteadhousehold-pinreset): the caller is a Restricted profile, a managed session, or in no household (Homestead 1.1.2). | Show the message. |
| `administrator-not-household` | [`create`](#post-pluginshomesteadcreate): the caller is an administrator account that isn't already a household's main account (Homestead 1.1.1.1). | Don't offer Add profile to an administrator. |
| `main-account-disabled` | Any route, Jellyfin's or Homestead's (Homestead 1.1.0): the caller is a profile whose main account is turned off in Dashboard → Users. Its sessions were signed out when that happened. | Sign out, as for a turned-off account. |
| `main-session-locked` | Any route, Jellyfin's or Homestead's (Homestead 1.1.11): the request was made with a web main-account session locked while a profile is in use ([the lock](#the-web-main-account-lock)). | Ask for the household PIN and send it to `verify-pin` for the main account, then retry. |

### `POST /plugins/homestead/create`

**Authorisation:** signed-in user. A main account, not one of its profiles.

```json
{
  "profileName": "Kids",
  "pin": "4321",
  "avatarColor": "#EC4899",
  "maxParentalRating": "6",
  "enabledFolders": ["e67b2d5a39cb400ba45a7b0a70198de7"],
  "blockedTags": ["adults"],
  "allowedTags": [],
  "lockoutMinutes": 5,
  "masterPin": "1234",
  "bypassPinOnLocalNetwork": false,
  "profileImage": null
}
```

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `profileName` | string | Yes | Display name. |
| `pin` | string | No | Exactly 4 digits (Homestead). Omit for no PIN. A PIN saved earlier with another length still works until it is changed. |
| `avatarColor` | string | No | Hex colour. Defaults to `#1F77B4` when left out, `#00A4DC` when empty or not a colour. Since 1.1.18, while the profile's picture is a built-in avatar, Homestead stores that avatar's own `color` (see [`/avatars`](#get-pluginshomesteadavatars)) whatever is sent, here and on `/update`. |
| `transparentAvatar` | boolean | No | Don't paint the colour behind the picture. |
| `profileType` | string | No | `Full` or `Restricted` (any case). Left out or `""`: no type is stored, which reads as `Full` (Homestead 1.1.1). Anything else is `400` "A profile type must be Full or Restricted.". |
| `maxParentalRating` | string | No | A rating score, such as `"6"`, `"10"`, `"14"` or `"17"`. Never above the main account's. Omit for no limit of its own. Below `18` the profile also blocks unrated items; see [How restrictions reach a profile](#how-restrictions-reach-a-profile). |
| `enabledFolders` | GUID[] | No | The libraries it may see. Omit or `null` for every library the main account has, including ones added later. A list needs at least one library the main account has: since Homestead 1.1.17 a list that gives none (`[]`, ids that aren't libraries, or only libraries the main account can't see) is a `400`, "Choose at least one library." |
| `blockedTags` | string[] | No | Tags it must not see, on top of the main account's. |
| `allowedTags` | string[] | No | If set, it sees only items with one of these tags. Untagged items are hidden too. `400` if none of them is allowed for the main account. |
| `lockoutMinutes` | integer | No | Minutes before it locks. `0` is never. Defaults to 5. |
| `masterPin` | string | When the main account has a PIN | The main account's PIN. |
| `bypassPinOnLocalNetwork` | boolean | No | Skip the PIN on the home network. Stored always, but only has an effect while the server's `allowLanPinBypass` setting is on. |
| `profileImage` | string | No | See [Uploading a picture](#uploading-a-picture). |
| `profileImageThumb` | string | No | The picture's small version. |
| `avatarLibraryId` | string | No | A picture from the avatar library. Wins over `profileImage`. |

Response: `{ "profileUserId": "…", "profileName": "Kids" }`.

Errors: `400` for a bad PIN, a taken name, the profile limit, or allowed tags the main
account doesn't allow; `403` `administrator-not-household` (Homestead 1.1.1.1), "Administrator accounts can't have profiles. Sign in with the account that will be the household's main account.", for an
administrator account that isn't already a household's main account: administrators don't
add profiles or start a household, as in the Starkfin apps.

### `POST /plugins/homestead/update`

**Authorisation:** signed-in user.

Takes the same fields as `/create`, plus `profileId`. Most fields left out stay as they
are; these don't (send only what changed to [`update-partial`](#post-pluginshomesteadupdate-partial) instead):

| Field | Left out or `null` |
| --- | --- |
| `profileName` | Required. |
| `avatarColor` | Resets to `#1F77B4`. |
| `maxParentalRating` | Removes the profile's own limit. The main account's still applies. So does the unrated block that comes with a limit below 18, if the main account's limit is below 18. |
| `enabledFolders` | Every library the main account has, including ones added later. |

The age limit and libraries (Homestead 1.1.22, here and on `update-partial`):

- **`maxParentalRating`:** a score as text (`"13"`, digits only, at most 10000; Jellyfin's own go up to 1001), or `"none"` or
  `""` for no limit. Anything else (`"abc"`, `"13.5"`, `"-1"`) is refused (`400`, "That isn't an
  age limit.") and nothing changes. Before, it removed the limit. `/create` refuses it too.
- **`enabledFolders`:** at least one library the main account has. An empty list, or one naming
  only libraries it can't see, is refused (`400`, "Choose at least one library."). Before, it
  left the profile with no library at all.
- **`allLibraries: true`:** every library the main account has, now and later: the explicit
  spelling of a left-out `enabledFolders`. With an `enabledFolders` list as well: `400`.
  `allLibraries: false` with no `enabledFolders` list: `400` ("allLibraries: false needs an
  enabledFolders list.").

Other values worth knowing:

- **`pin`:** `""` clears it, `null` keeps it. The main account's PIN is the household PIN: from Homestead 1.1.21 it can be changed but not cleared (`400`, "A household needs a PIN to approve changes to profiles."). A main account with no PIN yet (from before 1.1.21) may still send `""`; nothing changes.
- **`allowedMenuItems`:** Homestead 1.1.2, a Restricted profile's plugin menu items (keys); `[]` clears them, `null` keeps them. Ignored for the main account. Kept tidy: trimmed, at most 50, each at most 200 characters.
- **`profileType`:** `null` or `""` keeps it. Ignored for the main account, which is always `Full`.
- **`profileImage`:** `""` clears it, `null` keeps it.
- **`blockedTags`, `allowedTags`:** `[]` clears them, `null` keeps them. Ignored for the
  main account.
- **Rating sub-score:** a sub-score set in Dashboard → Users (TV-PG against TV-PG-V) is kept
  while the rating stays the same.
- **The caller's own row** (Homestead 1.1.10): an account with no Homestead row gets one here
  only if it may have a household (an ordinary account, or a main account its profiles name);
  an administrator outside a household gets `403` `administrator-not-household`.

**Bounds** (Homestead 1.1.10, on `/create` and `/update`; each is a `400` with a sentence,
checked before the PIN or anything else): `blockedTags` and `allowedTags` at most 100 each, each at most 100
characters; `enabledFolders` at most 1,000; `allowedMenuItems` at most 60; names at most 256
characters (a profile's name, as before, 32); `maxParentalRating` at most 64; a picture
address other than a `data:` value at most 2,048 characters, and `profileImageThumb` at most
1 MB; `pin` and `masterPin` at most 16 characters.

Returns `200`. Errors as for `/create`.

### `POST /plugins/homestead/update-partial`

**Authorisation:** signed-in user. Homestead 1.1.22.

The same body as [`/update`](#post-pluginshomesteadupdate), but every field left out or sent as
`null` stays as it is: the name, colour, age limit and libraries included. Send only what
changed:

```json
{ "profileId": "a90f11cb-42a1-432d-94bb-97cc2d42ef8b", "profileName": "Sam", "masterPin": "1234" }
```

- "No limit" is `"maxParentalRating": "none"`, and "every library" is `"allLibraries": true`.
- **Only call it on a server that has it:** `supportsPartialUpdate: true` on every `/list` row and
  in `/preferences`. A route of its own, not a flag on `/update`, so an older server answers `404`
  and a body with fields left out can never be read there as "no limit, every library". On a
  `404`, send the full form to `/update`.

Answers as `/update`.

### `POST /plugins/homestead/delete`

**Authorisation:** signed-in user.

Deletes a profile and its Jellyfin account.

```json
{ "profileId": "a90f11cb-42a1-432d-94bb-97cc2d42ef8b", "masterPin": "1234" }
```

Returns `200`. `500` if the account couldn't be deleted; it's disabled instead, so it can't
be signed in to, and the profile stays listed so you can try again.

### `GET /plugins/homestead/libraries`

**Authorisation:** signed-in user.

The libraries the main account can see, which are the ones it can give a profile.

```json
[{ "id": "e67b2d5a39cb400ba45a7b0a70198de7", "name": "Movies", "collectionType": "movies" }]
```

### `GET /plugins/homestead/ratings`

**Authorisation:** signed-in user.

The ratings of the server's **Preferred metadata country**, one entry per age, for a
profile's rating limit. These are the ratings Jellyfin scored the library with.

```json
{
  "country": "GB",
  "ratings": [
    { "score": 0, "labels": ["0+", "All", "E", "G", "U"] },
    { "score": 12, "labels": ["12A", "12PG"] },
    { "score": 15, "labels": ["15"] }
  ]
}
```

Send `score` as `maxParentalRating` to [`/create`](#post-pluginsprofilescreate) or
[`/update`](#post-pluginsprofilesupdate). Adult and banned ratings aren't listed; leave the
limit out for those. `ratings` is empty if Jellyfin has no table for the country.

Unlike `/Localization/ParentalRatings`, this doesn't add Jellyfin's generic ages
(`10`, `13`, `14`, `21`) to countries that don't have them.

### How restrictions reach a profile

A profile is a hidden Jellyfin account. Every time it's opened, through the switcher or by
signing in on another app, Homestead writes its policy from the main account's:

- **Copied:** libraries, rating, tags, remote access, playback, downloads, Live TV,
  channels, allowed devices and schedules.
- **The stricter of the two:** bitrate, session count, forced transcoding, SyncPlay and
  blocked unrated items. A limit set on the profile's own account in Dashboard → Users
  counts as the profile's. Everything else follows the main account, both tighter and
  looser.
- **Never more than the main account:** management permissions. A profile is never an
  administrator.
- **Unrated items with an age limit:** a profile whose rating limit, after it is held to the
  main account's, is below `18` blocks unrated items of every type (`BlockUnratedItems`
  holds every `UnratedItem` value), as an account limited in Dashboard → Users does. At `18`
  or more, or with no limit, it blocks only what its main account blocks, plus anything set
  on the profile's own account. This is written when the profile is created or saved and on
  every switch and sign-in. Removing the limit, or raising it to `18` or more, removes the
  block at once; the main account's own blocks stay. While the limit is below 18 a single
  type can't be unblocked on the profile's account: the next switch blocks it again.

A library granted to or removed from a profile in Dashboard → Users is kept: Homestead
records the list it last wrote (`LastAppliedFolders`), and a list that differs from it was
changed by someone. A reset to "all libraries" is still repaired. A profile set to every
library always follows its main account.

If none of a profile's allowed tags is still allowed for its main account, it's given a
placeholder tag that no item carries, so it sees nothing until it's edited.

---

## Sign-in from other apps

**Homestead:** removed. Homestead never changes `/Users/AuthenticateByName`,
`/Users/Public`, `/Users/Me` or `/QuickConnect/Initiate`, and a PIN never signs anyone in
through Jellyfin's own sign-in. Apps sign the main account in with its password, then open
profiles with `POST /plugins/homestead/switch` using the main account's token. See
[Security](security.md).

---

## Client script

The browser has to load `profiles.js` for any of the switcher to appear. Homestead adds its
tags to `index.html` as the page is served; the file on disk is never changed. Since Homestead
1.1.19 that is the only way (`mechanism.mode` is always `middleware`): the legacy modes that
edited `index.html` on disk are removed, and any tags they left there are taken back out.

An `index.html` with no Homestead tags is normal. Read `mechanism` from `GET /admin/mappings`
instead. Samsung Tizen packages need the loader described in
[troubleshooting](troubleshooting.md#samsung-tizen).

### `GET /plugins/homestead/profiles.js`

**Authorisation:** anonymous.

The client script, as `application/javascript`.

| Header | Value |
| --- | --- |
| `ETag` | The plugin version. |
| `Cache-Control` | `public, max-age=300, must-revalidate` |

Returns `304` when `If-None-Match` matches. A browser picks up a new version within five
minutes even if the `?v=` on its script tag is out of date.

---

## Translations

English is built into `profiles.js`. Other languages are one JSON file each in
`Web/i18n/`. Jellyfin's Display language for the signed-in user decides which file is
fetched, and English fetches nothing. If a file is missing or fails, the text stays English.

To add a language, see [the translation guide](../Web/i18n/README.md).

### `GET /plugins/homestead/i18n/{locale}`

**Authorisation:** anonymous.

One language's strings, as a flat object. `{locale}` may end in `.json`.

```json
{ "gate.whosWatching": "Qui regarde ?", "common.cancel": "Annuler" }
```

| Status | Meaning |
| --- | --- |
| `200` | The strings. |
| `304` | `If-None-Match` matched. |
| `404` | No translation for that code. |
| `503` | The file couldn't be read. Stay on English and try later. |

`ETag` is `"{pluginVersion}-{locale}"` and `Cache-Control` is the same as
`profiles.js`. There's no route listing the languages. They're written into
`profiles.js` as it's served, on the line marked `__HOMESTEAD_LOCALES__`.

---

## Images

### `GET /plugins/homestead/image/{profileId}`

**Authorisation:** anonymous, with the picture key.

A profile's stored picture, at the address `/list` gives:
`/plugins/homestead/image/{profileId}?k={key}&v={version}`. `k` is the profile's picture key
(32 hex characters, Homestead 1.1.0); without it, or with another, the answer is `404`. `v`
changes with the picture. Add `&size=thumb` for the small version. If there's no small
version, the full one is sent, so `size=thumb` is always safe; use it in grids.

Returns `404` if there's no stored picture.

All four image routes send:

| Header | Value |
| --- | --- |
| `Cache-Control` | `private, max-age=3600` |
| `ETag` | From the file's size and modified time. |
| `Last-Modified` | The file's modified time. |
| `X-Content-Type-Options` | `nosniff` (Homestead 1.1.0) |

Send `If-None-Match`, or every picture is downloaded again on every page load.

### Uploading a picture

`profileImage` and `profileImageThumb` on `/create` and `/update` take a
`data:image/…;base64,…` value. The size limit is set by the server's picture quality: 2, 4
or 8 MB. `GET /avatars` reports it, and the size to draw at.

The server doesn't resize or convert anything, so the client draws both sizes itself, at
the sizes `GET /avatars` gives. JPEG, PNG, WebP and GIF are accepted; SVG isn't. The
header must be exactly `data:image/png;base64` (or `jpeg`, `webp`, `gif`) and the bytes
must start with that format's own signature (Homestead 1.1.0). Homestead 1.1.10: a link to
another site (`http(s)`) isn't taken (`400`), and links an older version stored are removed
at start-up, so the profile shows its letter: members' devices fetched them from that server.

### `POST /plugins/homestead/quickconnect/authorize`

**Authorisation:** signed-in user: a household's main account, or one of its **Full**
profiles (Homestead 1.1.0).

```json
{ "Code": "123456", "HouseholdPin": "1234" }
```

Approves the Quick Connect code another device shows, for the caller's **own** account,
after the household PIN (the main account's), checked with the same allowance and answers as
every other door to it. Jellyfin's own `POST /QuickConnect/Authorize` stays refused for every
profile, so for a profile this is the only way. The new device's sign-in then stands once,
within Jellyfin's ten minutes, on a device the profile is allowed on, while it is still Full.

Returns `204`. Errors: `400` for no code, or one Jellyfin doesn't know or has expired
("That code isn't valid or has expired."), and for a wrong household PIN; `401` without a
session; `403` with `X-Homestead-Refusal: restricted-profile` for a Restricted profile, or
`not-in-household` for an administrator outside a household (Homestead 1.1.5: any other account in
no household is the main account of a household of one, as for `me/picture`); `409` when the
household has no PIN (set one with `/update` on the account itself);
`429` from the household PIN's allowance, or after 10 approvals in 10 minutes.

### `GET /plugins/homestead/me/picture`

**Authorisation:** signed-in user: a household profile, a household main account, or
(Homestead 1.1.2.4) any other account that isn't an administrator. Any such account may start a
household, so with no profiles yet it is the main account of a household of one. It reads the
caller's own picture only.

```json
{ "ProfileImage": "/plugins/homestead/image/1f0c3a77-…?k=3f9c…&v=638690000000000000" }
```

`ProfileImage` is `null` when the caller has no picture. The bytes are at that address,
[`/image/{profileId}`](#get-pluginshomesteadimageprofileid) with the picture key.

Errors: `401` without a session; `403` with `X-Homestead-Refusal: not-in-household` for an
administrator outside a household, or a retired profile. Never `404`: apps can read a `404` as a
Homestead older than 1.1.0.

### `POST /plugins/homestead/me/picture`

**Authorisation:** signed-in user, as for `GET` above. No household PIN. It changes the
caller's own picture and nothing else; there is no profile id to name anyone else.

```json
{ "ProfileImage": "data:image/png;base64,…", "ProfileImageThumb": "data:image/png;base64,…" }
```

| Field | Type | Required | Description |
| --- | --- | --- | --- |
| `ProfileImage` | string | Yes, unless `AvatarLibraryId` is sent | The picture, as a `data:image/…;base64,…` value, under the same rules as on [`/update`](#post-pluginshomesteadupdate). An `http(s)` link isn't taken here. |
| `ProfileImageThumb` | string | No | The small version, as on `/update`. |
| `AvatarLibraryId` | string | No | Homestead 1.1.1: a built-in avatar (`starter-fox`) or an avatar-library picture by id, as on `/update`. Stored byte for byte. Since 1.1.18 a built-in avatar also sets the profile's `avatarColor` to the avatar's own `color` and turns `transparentAvatar` off; the answer then carries `AvatarColor`. |

A built-in avatar (one whose bytes are in `avatars.json`) also becomes the account's Jellyfin
picture, unless the account has its own photo there (Homestead 1.1.1; the same happens on
`/create` and `/update`).

Homestead 1.1.1: on `me/picture`, `/create` and `/update` the account's synced avatar choice is
written too, the one the apps read: Jellyfin DisplayPreferences `starkfin-profile`, client
`starkfin`, CustomPrefs `avatar` (the avatar's id, such as `fox`; `""` for a letter, a removed
picture or an uploaded photo) and `avatarChanged` (now, Unix milliseconds, as a string). The
other CustomPrefs keys are kept. At start-up, an account with no `avatar` key whose picture is a
built-in avatar is given that id, stamped `"0"`.

Returns `{ "ProfileImage": "<url>" }`. A main account with no record of its own (one with
profiles, or a household of one) gets one, as `/update` makes it.

Errors: `400` for no picture or one `/update` would refuse, with the same message;
`401` without a session (with or without a body); `403` `not-in-household` for an
administrator outside a household, or a retired profile; `429` after 20 in 10 minutes. Never `404`.

### `GET /plugins/homestead/me/avatar-suggestion`

**Authorisation:** signed-in user, as for [`me/picture`](#get-pluginshomesteadmepicture) (1.1.2.4: any account but an administrator outside a household). Homestead 1.1.1.

```json
{ "AvatarId": "starter-owl" }
```

A built-in avatar, at random, that no account in the caller's household has as its picture or
its synced choice; any offered one when all are taken. For preselecting in Add profile and the
first-use step. Errors: `401`; `403` `not-in-household`.

### `POST /plugins/homestead/me/first-avatar`

**Authorisation:** signed-in user, as for [`me/picture`](#get-pluginshomesteadmepicture) (1.1.2.4: any account but an administrator outside a household). Homestead 1.1.1. The first-use avatar
step for the caller (the apps' rule, without the device-local step):

| Order | When | Then | `Reason` |
| --- | --- | --- | --- |
| 1 | The synced choice has an `avatar` key, empty included | Nothing | `chosen` |
| 2 | Its picture (Homestead's, else Jellyfin's) is a built-in avatar | `avatar` = that id, stamped `"0"` | `adopted` |
| 3 | It has its own photo | `avatar` = `""`, stamped now | `photo` |
| 4 | Otherwise | Ask | `ask` |

```json
{ "Ask": true, "Reason": "ask", "AvatarId": null, "Suggested": "starter-owl" }
```

Body (optional): `{ "KeepLetter": true }` writes `avatar` = `""`, stamped now ("Keep my letter",
or Back), and answers `Reason` `kept`. Choosing an avatar goes through
[`me/picture`](#post-pluginshomesteadmepicture). Errors: `401`; `403` `not-in-household`.

### Restricted profiles

Homestead 1.1.1. A **Restricted** profile's changes are checked on the server, on every
route, by whose code handles the request:

- **Jellyfin's own routes:** reading passes. Changes pass only for playback and its reporting
  (including `PlaybackInfo` and ending an encoding), played, favourites, ratings, `UserData`,
  session capabilities, sign out, ping, client logs and the sign-in routes; remote control
  (`Sessions/{id}/Playing`, `/Playing/{command}`, `/Command`, `/Command/{command}`, `/Message`,
  `/Viewing`, `/System/{command}`) only of a session that is the profile's own (also in a
  managed session; the main account and Full profiles aren't limited by this);
  `Users/Configuration` for its own account, where only `AudioLanguagePreference`,
  `PlayDefaultAudioTrack`, `SubtitleLanguagePreference`, `SubtitleMode`,
  `RememberAudioSelections`, `RememberSubtitleSelections` and `EnableNextEpisodeAutoPlay` are
  taken from the request and every other field keeps the server's value (a whole, stale
  object is fine: the save succeeds, and what was ignored is logged at debug); and
  `DisplayPreferences` only for the ids `starkfin-profile` and `starkfin`.
- **Any other plugin's routes:** reading passes; changes pass only for a plugin the
  administrator allowed (`admin/restricted-plugins`).
- **Homestead's routes** keep their own rules.

A refused change is `403`, `X-Homestead-Refusal: restricted-profile`, with the body
`{"error":"restricted-profile","message":"Ask the main account to change this."}`. A Full profile, the main
account and accounts outside a household aren't affected.

### `POST /plugins/homestead/manage/start`

**Authorisation:** signed-in user: a household's main account, or one of its Full profiles.

```json
{ "ProfileId": "8e3cdfa5-79a8-4bb9-bd9a-0e96b7dc974a", "HouseholdPin": "1234" }
```

Opens a **managed session** as a Restricted profile of the caller's household: a session in
which that profile may change what any ordinary account can, plugins' user settings included.
The household PIN is checked when the household has one, with the same allowance as every
other door to it. Returns:

```json
{ "AccessToken": "…", "UserId": "8e3cdfa579a84bb9bd9a0e96b7dc974a", "ProfileName": "Kids", "IdleMinutes": 15 }
```

The session is on a device of its own (`homestead-manage-…`), so the profile's own sessions
are left alone and stay Restricted. It ends on `manage/end`, after 15 minutes unused, 60
minutes after it opened, when the profile stops being a Restricted profile of that household
or its main account is turned off, and when the server restarts; ending signs the token out.

Errors: `401`; `403` `manage-not-allowed` (a Restricted caller, a Full target), or
`main-account-disabled`; `404` for a profile not in the caller's household; the household
PIN's own `400` and `429`; `429` after 20 in 10 minutes.

### `GET /plugins/homestead/household-pin/reset`

**Authorisation:** signed-in user. Homestead 1.1.2.

```json
{ "Available": true, "MainAccountName": "alex" }
```

`Available` is `true` for the household's main account and its Full profiles; `false` for a
Restricted profile, a managed session or an account in no household. A `404` means a Homestead
older than 1.1.2: say "Ask your server's administrator to reset the household PIN."

### `POST /plugins/homestead/household-pin/reset`

**Authorisation:** signed-in user: the household's main account or a Full profile. Not a
Restricted profile and not a managed session (`403` `pin-reset-not-allowed`). Homestead 1.1.2.

```json
{ "Password": "the main account's password", "NewPin": "2468" }
```

The password is the household's **main account's**, typed now (a kept or managed session
isn't enough). Homestead 1.1.10: for an account of Jellyfin's own sign-in provider it is
checked against the stored hash, as that provider does, without signing in, so a wrong one
never counts toward Jellyfin's account lockout (which would turn the main account and every
profile off). An account of another provider (LDAP and the like) is checked by Jellyfin's
sign-in, which makes no session; there a wrong one counts as a wrong sign-in does. Every
attempt is counted here: 5 in 15 minutes per household, then `429`. Each attempt is logged.

Answers `204`; the household PIN is the new one, and the household's PIN lockouts are cleared.
Devices holding a copy of the old PIN find it out of date on their next check, as after any
change. Errors: `400` "A PIN must be 4 digits." or "That isn't the main account's password.";
`401`; `403` `pin-reset-not-allowed` or `main-account-disabled`; `429`.

### `GET /plugins/homestead/household/plugins`

**Authorisation:** signed-in user: the household's main account or a Full profile
(`403` `manage-not-allowed` otherwise). Homestead 1.1.2.

```json
[ { "Name": "Jellyfin Enhanced", "ChangesAllowed": false } ]
```

The installed plugins (Homestead and Jellyfin's built-in ones aside) and whether a Restricted
profile may make changes through each, as the administrator set it. Edit Profile's Extra menu
items uses it to say which items can only show.

### `GET /plugins/homestead/household/menu-items`

**Authorisation:** signed-in user: the household's main account or a Full profile
(`403` `manage-not-allowed` otherwise). Homestead 1.1.3.

```json
[ { "Key": "drawer:.je-nav-bookmarks-item", "Name": "Bookmarks", "Plugin": "Jellyfin Enhanced", "Where": "drawer", "LastSeen": "2026-12-08T18:02:11Z" } ]
```

The items other plugins add to Jellyfin's menu page, side menu, user dropdown, header and home
tabs that the household's browsers have seen (see [Extra menu items](#extra-menu-items)), so
Edit Profile lists them on a device that hasn't seen them. `Where` is `menu`, `drawer`,
`dropdown`, `tab` or `header`. Homestead 1.1.7: only items seen in the last 30 days are
listed, and `LastSeen` (UTC) says when a browser last reported each one.

### `POST /plugins/homestead/household/menu-items`

**Authorisation:** signed-in user: the household's main account or a Full profile
(`403` `manage-not-allowed` otherwise). Homestead 1.1.3.

```json
{ "Items": [ { "Key": "dropdown:#jellyfinEnhancedUserMenuLink", "Name": "Jellyfin Enhanced", "Plugin": "Jellyfin Enhanced", "Where": "dropdown" } ] }
```

Adds what this browser sees to the household's list: a new key is added, a changed name or
plugin is updated, nothing is removed. At most 60 items per household are kept, the newest. A
key the web doesn't make, one of Homestead's own elements (`jpf-`, `profiles-`) or an item with
no name is dropped. Names are kept to 80 characters and plugins to 60. Returns `204`. Errors:
`401`; `403` `manage-not-allowed`; `429` after 30 in 10 minutes.

Homestead 1.1.7: each reported item's `LastSeen` is set to now (for an item already stored,
at most every 12 hours), and every household's items not seen for 90 days are removed, as they
are once at start-up. Items stored before 1.1.7 have no time: from Homestead 1.1.9 they are
stamped with the time the server first loads them (at start-up or the next report) and kept, so
they age from the upgrade (1.1.7 and 1.1.8 removed them at their first start-up; a browser that
still saw one reported it again). An ordinary account in no household (a household
of one) keeps its items under its own id: reporting never creates a Homestead row
(`ProfileMapping`) for it.

### `POST /plugins/homestead/household/menu-items/forget`

**Authorisation:** signed-in user: the household's main account or a Full profile
(`403` `manage-not-allowed` otherwise). Homestead 1.1.7.

```json
{ "Key": "tab:2" }
```

Takes one item off the household's list, for Edit Profile's Forget on an item whose plugin is
gone. A profile that has it allowed keeps it allowed (harmless if the plugin comes back). A
browser that still sees the item reports it again. Returns `204`, also for a key that isn't on
the list. Errors: `400` with no key; `401`; `403` `manage-not-allowed`; `429` after 30 in 10
minutes.

### Extra menu items

Homestead 1.1.2. A Restricted profile sees, on the web, none of the items other
plugins add to Jellyfin's menu page and side menu, except those its main account allows in
Edit Profile (`allowedMenuItems`). The web names each item by a key made from its element:
`menu:` or `drawer:`, then `#` and its id, else `.` and its own class, else its address
(for example `drawer:.je-nav-bookmarks-item`). Seerr's entries stay hidden whatever is chosen.
Showing an item doesn't let the profile change anything the guard refuses.

Homestead 1.1.7: Edit Profile lists only items seen in the last 30 days, each with Forget. An
allowed item that isn't listed (not seen lately, or forgotten) isn't shown and stays allowed:
the web sends it back unchanged on Save.

### `GET /plugins/homestead/manage/state`

**Authorisation:** signed-in user. `{ "Managed": true, "ProfileName": "Kids", "ProfileId": "…" }`
for a managed session, `{ "Managed": false }` for any other.

### `POST /plugins/homestead/manage/end`

**Authorisation:** signed-in user: the managed session itself. Ends it and signs its token out. `204`;
`404` for a session that isn't managed.

---

## Library artwork (removed)

Homestead 1.1.19 removes per-profile library artwork: `GET /library-artwork`,
`GET /library-artwork/{profileId}`, `POST /library-artwork` and
`GET /library-art/{profileId}/{libraryId}` no longer exist (Jellyfin answers `404` or `405`,
depending on the path), and `/switch` no longer sends
`libraryArtwork`. Pictures stored by an older version stay on the server, unused. Folder
pictures are still left out of what accounts with content restrictions are sent (see
[library artwork](library-artwork.md)).

---

## Devices (removed)

Homestead 1.1.19 removes the per-profile device allowlist (`allowedDeviceIds`) and the device
list behind it, with its routes (`GET /devices` and `devices/delete`, `merge`,
`merge-duplicates` and `rename`, which no longer exist; Jellyfin answers `404` or `405`,
depending on the path). A profile opens on any device, as one with an
empty list always did. An `allowedDeviceIds` sent to `/create` or `/update` is ignored.

---

## Household remote

A household's main account can list the TVs signed in to its own profiles (and its own),
and play on them and control them, without Jellyfin's "Allow remote control of other users",
which reaches every user's devices on the server. A profile's app keeps using
Jellyfin's own `/Sessions` routes for its own TVs.

A profile with its own PIN is left out: its TVs aren't listed, and a relay to one answers
`404` like a session that doesn't exist. Opening it needs that PIN, so the remote doesn't
show what it plays or control it. A profile without a PIN, and the main account's own
sessions whatever its PIN, are in. A PIN set or removed counts from the next request.

Every request is checked against the sessions as they are at that moment. A session outside
the caller's household answers exactly as one that doesn't exist (`404`). A server without
Homestead 1.0.3 answers `404` to all four routes: fall back to Jellyfin's `GET /Sessions`.
The switch routes below need Homestead 1.0.4; an older server answers `404` to them.

### `GET /plugins/homestead/remote/sessions`

**Authorisation:** signed-in user: a household's main account only. A profile gets `403`
with `X-Homestead-Refusal: main-account-required`.

The household's sessions (the main account's and its PIN-less profiles') that take remote
control and were active in the last
`activeWithinSeconds` (query; 60 to 43200, default 43200). The caller's own sessions are
included. Each has the names and formats of Jellyfin's `GET /Sessions`, so read it with your
Jellyfin session type, but only these fields are sent:

```json
[{
  "Id": "8e3cdfa579a84bb9bd9a0e96b7dc974a",
  "UserId": "a90f11cb42a1432d94bb97cc2d42ef8b",
  "DeviceId": "tvOS_0F6B3F2E",
  "DeviceName": "Den",
  "Client": "Starkfin tvOS",
  "LastActivityDate": "2026-11-21T09:41:46.806Z",
  "LastPlaybackCheckIn": "2026-11-21T09:41:40.112Z",
  "SupportsMediaControl": true,
  "SupportsRemoteControl": true,
  "PlayableMediaTypes": ["Video"],
  "SupportedCommands": ["SetAudioStreamIndex", "SetSubtitleStreamIndex"],
  "PlayState": { "PositionTicks": 0, "IsPaused": false }
}]
```

`NowPlayingItem` is there only while something plays. It's Jellyfin's item with only the
fields a remote shows: the title, series, season and episode, year, length, ratings and image
tags, and the audio and subtitle tracks in `MediaStreams` (never the file's path, a subtitle's
path or delivery URL, or the video stream). Errors: `401`, `403`, `429`.

### `POST /plugins/homestead/remote/sessions/{sessionId}/play`

**Authorisation:** signed-in user: a household's main account only, as above.

```json
{ "itemIds": ["a90f11cb42a1432d94bb97cc2d42ef8b"], "playCommand": "PlayNow", "startPositionTicks": 6000000000, "mediaSourceId": "a90f11cb42a1432d94bb97cc2d42ef8b", "audioStreamIndex": 1, "subtitleStreamIndex": -1 }
```

Jellyfin's `POST /Sessions/{sessionId}/Playing`, relayed with the caller in control.
`playCommand` is `PlayNow` (the default), `PlayNext`, `PlayLast` or `PlayShuffle`. One to 50
item ids. `subtitleStreamIndex` `-1` turns subtitles off; `startIndex` is optional.

Returns `204`. Errors: `400` (the body says what was wrong), `401`, `403`
(`main-account-required`, or `profile-limits` when the TV's profile can't see an item or
may not play media at all),
`404` (a TV that doesn't exist, has just gone, or isn't in your household: the same answer
for each), `429`, `503` (Jellyfin couldn't deliver it to the TV; try again).

### `POST /plugins/homestead/remote/sessions/{sessionId}/playstate`

**Authorisation:** signed-in user: a household's main account only, as above.

```json
{ "command": "Seek", "seekPositionTicks": 6000000000 }
```

Jellyfin's `POST /Sessions/{sessionId}/Playing/{command}`, relayed. `command` is `Stop`,
`Pause`, `Unpause`, `PlayPause`, `NextTrack`, `PreviousTrack`, `Seek` (with
`seekPositionTicks`), `Rewind` or `FastForward`. Returns `204`. Errors as for `/play`,
without `profile-limits`.

### `POST /plugins/homestead/remote/sessions/{sessionId}/command`

**Authorisation:** signed-in user: a household's main account only, as above.

```json
{ "name": "SetVolume", "arguments": { "Volume": "30" } }
```

Jellyfin's `POST /Sessions/{sessionId}/Command`, relayed, for these only:
`SetAudioStreamIndex` and `SetSubtitleStreamIndex` (argument `Index`; `-1` turns subtitles
off), `SetVolume` (`Volume`, 0 to 100), `Mute` and `Unmute`; from Homestead 1.0.4 also
`SetMaxStreamingBitrate` (`Bitrate`, a whole number of bits a second above 0; a 1.0.3 server
answers `400`). Other arguments are dropped. Menu navigation, `DisplayContent`, messages and
typed text aren't relayed (`400`). Returns `204`. Errors as for `/playstate`.

### Switching a TV to your profile

When a Play on a household TV is refused with `profile-limits`, the main account can ask that
TV to switch to the main account's own profile (Homestead 1.0.4). The TV checks every
step with Homestead, so a message that didn't come from Homestead does nothing. A request
lasts 60 seconds, and a TV has at most one: asking again replaces it. Requests are kept in
memory only; a server restart forgets them.

| Step | Who | What |
| --- | --- | --- |
| 1 | phone | `POST /plugins/homestead/remote/sessions/{sessionId}/switch` |
| 2 | Homestead to the TV | Jellyfin's `GeneralCommand` `SendString`, `Arguments.String` = `starkfin:switch-profile:v1:<RequestId>`, the main account in control |
| 3 | the TV, or the phone | `GET /plugins/homestead/remote/switch/{requestId}` |
| 4 | the TV | `POST /plugins/homestead/remote/switch/{requestId}/state` |
| 5 | phone, if the TV needs the household PIN | `POST /plugins/homestead/remote/switch/{requestId}/pin` |
| 6 | Homestead to the TV | `SendString`, `starkfin:switch-approved:v1:<RequestId>` |
| 7 | the TV | `POST /plugins/homestead/remote/switch/{requestId}/redeem` |

States: `Sent`, `WaitingForPin`, `Approved`, `Switched`, `Declined`, and `Expired` (read
only: any request not `Switched` or `Declined` 60 seconds after step 1). A request is
forgotten a minute after it runs out. The TV is recognised by the `DeviceId` in its
`Authorization` header (the device the request was made for) and by the profile it was on
when asked; for `Switched`, and for reading, also by the profile it was asked to switch to.
Anyone else gets `404`, the same as for an id that doesn't exist. An approval can be used once, by a device signed in as the TV's profile that names the TV's device id.

### `POST /plugins/homestead/remote/sessions/{sessionId}/switch`

**Authorisation:** signed-in user: a household's main account only, as for `/play`.

```json
{ "ProfileId": "a90f11cb42a1432d94bb97cc2d42ef8b" }
```

`ProfileId` is the caller's own user id. The TV must be one of the household's, as for
`/play`, and not already on the caller's profile. Sends the TV step 2, and returns `202`:

```json
{ "RequestId": "5f0c3a1e9b7d4c2a8e6f1d3b5a7c9e0f", "ExpiresAt": "2026-11-21T09:42:46.806Z" }
```

Errors: `400` (no body, not an id, or not your own), `401`, `403` (`main-account-required`),
`404` (as for `/play`), `409` (the TV is already on your profile), `429` (counted with the
relays), `503` (the TV didn't get it; nothing is kept).

### `GET /plugins/homestead/remote/switch/{requestId}`

**Authorisation:** signed-in user: the account that asked (from any device), or the TV the
request is for.

```json
{ "State": "WaitingForPin", "TargetProfileId": "a90f11cb42a1432d94bb97cc2d42ef8b", "TargetProfileName": "Bard", "DeviceId": "tvOS_0F6B3F2E", "ExpiresAt": "2026-11-21T09:42:46.806Z" }
```

`TargetProfileName` is the main account's user name. The TV confirms a request here before it
acts on it; the phone reads it about once a second while it waits. Errors: `401`, `404`,
`429` (counted with the TV list's reads).

### `POST /plugins/homestead/remote/switch/{requestId}/state`

**Authorisation:** signed-in user: the TV the request is for.

```json
{ "State": "WaitingForPin" }
```

`WaitingForPin` (the TV shows its PIN prompt; only from `Sent`), `Switched` (the TV is on the
new profile; may be sent with the new profile's token) or `Declined` (the prompt was cancelled
on the TV). Repeating the state a request already has changes nothing. Returns `204`. Errors:
`400` (another state), `401`, `404`, `409` (not allowed from the request's state, finished, or run out), `429`.

### `POST /plugins/homestead/remote/switch/{requestId}/pin`

**Authorisation:** signed-in user: the household's main account that asked (a held play: its
profile or that profile's main account, see below).

```json
{ "Pin": "1234" }
```

The household PIN (the main account's own), only while the request is `WaitingForPin`. Counted
as `POST /verify-pin` counts a guess at the same PIN, with the same limits. When it's right,
the request is `Approved` and the TV gets step 6. Returns `204`. Errors: `400` (`Invalid PIN.`),
`401`, `404` (no such request, or not the caller's: a profile's token included; or the PIN was
right but the TV has gone, and the approval stands), `409` (the TV isn't asking for a PIN, the request has run
out, or the main account has no PIN), `429` (the PIN limits, or the command limit), `503` (the
TV didn't get the approval; it stands, and the TV can still use it). For a held play: the
PIN its `PinKind` names, as the caller is shown it; `TVOnly` (including a `Household` held play
for anyone but the household's main account) is `409` (`That PIN is typed on the TV.`), and no
PIN on record is `409`.

### `POST /plugins/homestead/remote/switch/{requestId}/redeem`

**Authorisation:** signed-in user: the TV the request is for, on the profile it was on.

No body. Uses the phone's approval: only when `Approved`, only once, only before the request
runs out. The TV skips its own PIN prompt only after a `204`. Errors: `401`, `404`, `409`,
`429`.

### Held plays: the PIN on the phone

When a phone's Play reaches a TV on Who's Watching whose profile needs a PIN, the TV holds the
play and tells Homestead which PIN it waits for (Homestead 1.0.5). The phone can then type
it there, whichever side is first. A held play is kept with the switch requests above: one
request per TV (a held play replaces a switch request and the other way round), 60 seconds,
in memory only. It starts `WaitingForPin`. Then, with the held play's `RequestId`:

| Step | Who | What |
| --- | --- | --- |
| H1 | the TV | `POST /plugins/homestead/remote/held-play` |
| H2 | the phone, after a Play | `GET /plugins/homestead/remote/sessions/{sessionId}/held-play` |
| H3 | the phone, or the TV | `GET /plugins/homestead/remote/switch/{requestId}` (answers in H2's shape) |
| H4 | the phone, unless `TVOnly` | `POST /plugins/homestead/remote/switch/{requestId}/pin`; right: Homestead sends the TV `starkfin:switch-approved:v1:<RequestId>` |
| H5 | the TV | `POST …/switch/{requestId}/redeem`, then `…/state` with `Switched` or `Declined` |

Who: the held play's profile (from any device) or its household's main account read it and
type its PIN, a profile with its own PIN included; anyone else gets `404`. The TV is
recognised by its device and profile, as for a switch. `Household` is checked against the main
account's PIN and `Profile` against the profile's own, each counted as `POST /verify-pin`
counts a guess at that PIN.

### `POST /plugins/homestead/remote/held-play`

**Authorisation:** signed-in user: the TV, with its own token. The held play's profile is the
token's account, and its device is the device that token belongs to (Jellyfin's device record).
A `DeviceId` in the header that names another device is refused. The account must have a live
session on that device.

```json
{ "PinKind": "Household" }
```

`Household` (the main account's PIN), `Profile` (the profile's own PIN in Homestead) or
`TVOnly` (a PIN only the TV can check). Returns `201`:

```json
{ "RequestId": "5f0c3a1e9b7d4c2a8e6f1d3b5a7c9e0f", "ExpiresAt": "2026-11-24T09:42:46.806Z" }
```

Errors: `400` (no body, an unknown kind, `Profile` for an account without its own profile PIN,
`Household` for an account outside a household), `401`, `404` (no live session of the caller
on its token's device, or a header naming another device), `429` (counted with the relays).

### `GET /plugins/homestead/remote/sessions/{sessionId}/held-play`

**Authorisation:** signed-in user: the session's own account, or that account's household main
account.

```json
{ "RequestId": "5f0c3a1e9b7d4c2a8e6f1d3b5a7c9e0f", "State": "WaitingForPin", "ProfileId": "c3d1b0a9e8f74d6c5b4a39281706f5e4", "ProfileName": "Kids", "PinKind": "Household", "ExpiresAt": "2026-11-24T09:42:46.806Z" }
```

Only a held play still waiting (`WaitingForPin` or `Approved`, not run out) for that session's
device and its current account. `ProfileName` is the Homestead profile name (a main account's
user name). A household PIN is the main account's to type: a `Household` held play reads
`PinKind: "TVOnly"` to anyone but the household's main account (the profile's own phone), here
and at `GET …/switch/{requestId}`. Errors: `401`, `404` (no such held play, or not the caller's to see: the same
answer), `429` (counted with the TV list's reads).

---

## Preferences

Each household chooses these for itself. A profile reads its main account's, and only the
main account can change them.

### `GET /plugins/homestead/preferences`

**Authorisation:** signed-in user.

```json
{
  "askOnStartup": true,
  "switcherLocation": "menu",
  "switcherMode": "gate",
  "masterUserId": "8e3cdfa5-79a8-4bb9-bd9a-0e96b7dc974a",
  "emergencyCodeConfigured": false,
  "alwaysStarkfinLook": false,
  "restrictedMayRequest": false,
  "administratorOutsideHousehold": false,
  "supportsPartialUpdate": true
}
```

| Field | Description |
| --- | --- |
| `askOnStartup` | Show "Who's watching?" once per browser session. |
| `switcherLocation` | Deprecated (Homestead 1.1.5): always `menu`. Switch profile is in Jellyfin's user menu; there's no Homestead button. Nothing behind it is stored since 1.1.19. |
| `switcherMode` | Deprecated. `gate` when `askOnStartup` is `true`, `native` when it's `false`. |
| `masterUserId` | The account these belong to, for caching. |
| `emergencyCodeConfigured` | An administrator has set an emergency code. Only then offer the emergency option. |
| `restrictedMayRequest` | Homestead 1.1.2: the administrator lets Restricted profiles request through Jellyfin Enhanced's Seerr proxy, and Jellyfin Enhanced is installed and active (`false` otherwise). The apps then offer them requesting, filtered by their age rating. The same value is on every `/list` row (bool, PascalCase as the rest). |
| `supportsPartialUpdate` | Homestead 1.1.22: the server has `update-partial`; the same value is on every `/list` row. Absent on an older server: send the full form to `/update`. |
| `administratorOutsideHousehold` | Homestead 1.1.1.1: `true` for an administrator account that isn't a household's main account. `askOnStartup` is then `false`, and the web offers it no Who's Watching, Add profile or Manage Profiles. |
| `alwaysStarkfinLook` | Server-wide, set by an administrator under [`admin/settings`](#post-pluginshomesteadadminsettings), not by the household. `true`: draw Homestead's screens in the Starkfin look, whatever Jellyfin theme the account uses. `false` (the default): Homestead's screens follow the account's Jellyfin theme. |

An account that hasn't chosen gets the server's defaults. Unknown stored values come back
as the defaults.

Homestead's own client lets one device keep its own `askOnStartup`. That's stored in the
browser only, so this route always returns the household's answer.

### `POST /plugins/homestead/preferences`

**Authorisation:** signed-in user.

```json
{ "askOnStartup": true }
```

Optional. `switcherLocation` and `switcherMode` are ignored (since Homestead 1.1.19;
before, a `switcherMode` of `native` or `gate` set `askOnStartup`). Returns the stored values in
the `GET` shape; cache those rather than what you sent. `401` for a profile.

---

## Avatar library

Pictures an administrator publishes for everyone to choose from, plus Starkfin's built-in
cartoons (ids `starter-<name>`, PNG) unless they're turned off. `starter-sunrise` is still
served and can still be chosen by id, for profiles that have it, but isn't listed. A
built-in one chosen by id is stored byte for byte, so `GET /image/{profileId}` answers the
original PNG. Choosing one copies it to the profile, so
removing it from the library later doesn't affect profiles that use it.

### `GET /plugins/homestead/avatars`

**Authorisation:** signed-in user.

```json
{
  "allowCustomUploads": true,
  "starterAvatarsEnabled": true,
  "image": { "quality": "high", "masterSize": 1024, "thumbSize": 256, "jpegQuality": 0.9, "maxBytes": 4194304 },
  "avatars": [
    { "id": "9f2c41a0b7d3", "displayName": "Fox", "url": "/plugins/homestead/avatars/9f2c41a0b7d3", "thumbUrl": "/plugins/homestead/avatars/9f2c41a0b7d3?size=thumb", "isStarter": false }
  ]
}
```

| Field | Description |
| --- | --- |
| `allowCustomUploads` | False when pictures must come from this library. The server then refuses uploads and links. Use `avatarLibraryId`. |
| `image` | The picture size and quality to send, and the byte limit. `quality` is `standard`, `high` or `maximum`. |
| `avatars[].displayName` | Free text. Escape it. |
| `avatars[].thumbUrl` | The small version, for grids. |
| `avatars[].isStarter` | A built-in avatar. Its id starts with `starter-`. |
| `avatars[].color` | Homestead 1.1.18: a built-in avatar's own background colour (`#RRGGBB`), `null` for the administrator's pictures. A profile that takes the avatar takes this as its `avatarColor`, as the Starkfin apps and the web page do. |
| `avatars[].group` | A built-in avatar's group, the picker's heading: `Animals`, `Fantasy`, `Space`, `Nature` or `Food` (1.1.0). `null` for the administrator's own. |

### `GET /plugins/homestead/avatars/{id}`

**Authorisation:** anonymous.

One avatar. `?size=thumb` for the small version. `404` if it's unknown, or it's a starter
avatar while those are off.

### `POST /plugins/homestead/admin/avatars`

**Authorisation:** administrator.

```json
{ "image": "data:image/jpeg;base64,…", "thumb": "data:image/jpeg;base64,…", "displayName": "Fox" }
```

`image` is required and must fit the picture quality's limit. `displayName` is trimmed to
60 characters and defaults to "Avatar". Returns the new entry. `400` for an unreadable or
oversized image.

### `DELETE /plugins/homestead/admin/avatars/{id}`

**Authorisation:** administrator.

Removes an avatar. Profiles using it keep their copy.

### `GET /plugins/homestead/admin/avatars/scan`

**Authorisation:** administrator.

Lists pictures in a folder on the server, for importing a set. `?path=` is the folder as
the server sees it.

```json
{ "folder": "/config/avatars", "truncated": false, "files": [{ "name": "kid.png", "size": 20481 }] }
```

At most 200 files; `truncated` says there were more.

### `GET /plugins/homestead/admin/avatars/scan/file`

**Authorisation:** administrator.

One file from that folder: `?path=` the folder, `?name=` the file name. The client resizes
it and posts it to `POST /admin/avatars`.

---

## Emergency disable

Turns Homestead's client script off until Jellyfin restarts, for every browser and every
account on the server (one switch, held in memory), for when Homestead is what's making the
interface unusable. It doesn't open other profiles or loosen any restriction; the server's
routes, its limits and the apps keep working. It does skip the profile screen, so on a
device signed in to a main account, the code gives that account.

### `POST /plugins/homestead/panic`

**Authorisation:** anonymous.

```json
{ "code": "correct-horse-battery-staple" }
```

Returns `{ "disabled": true }`. `400` for a wrong code, and also when no code is set, so
the response doesn't reveal which. `429` after 5 tries in an hour.

### `GET /plugins/homestead/panic-state`

**Authorisation:** anonymous.

`{ "disabled": false }`. Sent with `no-store`.

### `GET /plugins/homestead/admin/panic-status`

**Authorisation:** administrator.

`{ "isConfigured": true, "isCurrentlyDisabled": false }`. The code itself is never returned.

### `POST /plugins/homestead/admin/panic-code`

**Authorisation:** administrator.

`{ "code": "…" }`, 10 to 128 characters. An empty code turns the feature off.

---

## Admin

### `POST /plugins/homestead/admin/settings`

**Authorisation:** administrator.

Changes only the fields you send. Since Homestead 1.1.22, Jellyfin's own
`POST /Plugins/{id}/Configuration` changes nothing of Homestead's: the body is ignored whole and
a warning is logged. Settings change here, profiles through Homestead's own routes, and a whole
configuration by import.

| Field | Type | Description |
| --- | --- | --- |
| `maxProfilesPerUser` | integer | Profiles per account, 1 to 20. |
| `allowLanPinBypass` | boolean | Let a profile's own "bypass PIN on local network" work at all. Default `false`. "Local" is whatever Jellyfin counts as local, so turn it on only if Known proxies is set for your reverse proxy. |
| `disallowCustomAvatarUploads` | boolean | Pictures only from the avatar library. |
| `enableStarterAvatars` | boolean | Offer Starkfin's built-in avatars. |
| `defaultAskOnStartup` | boolean | Default for accounts that haven't chosen. |
| `alwaysStarkfinLook` | boolean | Draw Homestead's screens (the profile picker, PIN entry and the profile forms) in the Starkfin look for every account, whatever Jellyfin theme it uses. Default `false`: they follow Jellyfin's theme. |
| `profileImageQuality` | string | `standard` (512 px, 2 MB), `high` (1024 px, 4 MB) or `maximum` (2048 px, 8 MB). |

`400` if any field is out of range, and then nothing is changed.

### `GET /plugins/homestead/admin/mappings`

**Authorisation:** administrator, **or a Jellyfin API key** (this is the only route that takes an API key, so Home Assistant can read the profile list). `ProfileName` of a sub-profile is the name people see; the hidden account's username is not part of the answer and may carry a `-2` suffix.

Every account and profile, and whether the client script is reaching browsers.

```json
{
  "masterUsers": [{ "profileUserId": "8e3cdfa5-…", "profileName": "john", "requiresPin": true, "maxProfiles": 5, "limitOverride": null }],
  "subProfiles": [{ "profileUserId": "a90f11cb-…", "profileName": "Kids", "masterName": "john", "masterUserId": "8e3cdfa5-…", "requiresPin": false }],
  "injectionSucceeded": true,
  "isVersionStale": false,
  "indexPath": "/usr/share/jellyfin/web/index.html",
  "failureReason": null,
  "serviceAccount": "NT AUTHORITY\\NETWORK SERVICE",
  "isWindows": true,
  "pluginVersion": "1.1.23",
  "mechanism": { "mode": "middleware", "restartRequired": false, "middlewareActive": true }
}
```

| Field | Description |
| --- | --- |
| `subProfiles` | Group them by `masterUserId`. Names change. |
| `injectionSucceeded` | The script is reaching browsers. |
| `isVersionStale` | Always `false` since Homestead 1.1.19 (nothing is written to disk). |
| `failureReason` | What's wrong, or null. |
| `serviceAccount`, `isWindows` | The account Jellyfin runs as, for writing a permissions command. |
| `pluginVersion` | Includes `-beta` on beta builds. |

`mechanism`:

| Field | Description |
| --- | --- |
| `mode` | `middleware`, `both` or `file`. |
| `restartRequired` | This version was installed after Jellyfin started. It isn't fully active until a restart. Don't show it as a failure. |
| `runningVersion` | The version running now. |
| `newestInstalledVersion` | The newest version on disk, or null. |
| `newerVersionInstalled` | An update is waiting for a restart. Null means unknown, not "no". |
| `middlewareRegistered` | The middleware was set up at startup. |
| `middlewareActive` | It has served the web page at least once. This is the "working" signal. |
| `middlewareServed`, `middlewareLastServedUtc` | Pages served since startup, and when last. |
| `middlewareError` | Why the last page couldn't have the tags added, or null. |

### `POST /plugins/homestead/admin/reset-pin`

**Authorisation:** administrator.

`{ "profileId": "…" }`. Clears that profile's PIN. `404` if it isn't a profile. From Homestead 1.1.21, `400` for a household's main account: the household PIN is never cleared, and its main account resets it with "Forgot the PIN?" (`household-pin/reset`, its password and a new PIN). An administrator who needs to can reset that Jellyfin password first.

### `POST /plugins/homestead/admin/cleanup-orphans`

**Authorisation:** administrator.

Finds records for Jellyfin users that were deleted outside Homestead. They still count
against the profile limit. From Homestead 1.1.5 a user deleted while the plugin is running is
cleaned up at once, by these same rules, so this finds only what was deleted while Homestead
wasn't installed or running. `?apply=false`, the default, only reports:

```json
{
  "applied": false,
  "orphans": [{ "profileUserId": "a90f11cb-…", "masterUserId": "5f2c8a11-…", "profileName": "Sam", "reason": "the profile's Jellyfin user was deleted" }],
  "deadGroups": [],
  "deadMembers": []
}
```

`?apply=true` removes them and returns
`{ "applied": true, "removedMappings": 1, "removedGroups": 0, "removedMembers": 0 }`.
`deadGroups`, `deadMembers`, `removedGroups` and `removedMembers` are always empty or `0` from
Homestead 1.1.6 (links are removed); they stay for clients that read them.
There's no undo. Devices are never removed by this.

### `GET /plugins/homestead/admin/sessions`

**Authorisation:** administrator.

Every live session, with the household it belongs to, most recent first.

```json
[{
  "sessionId": "8a1c...",
  "userId": "a90f11cb-…",
  "username": "Sam",
  "masterUsername": "Dad",
  "isSubProfile": true,
  "deviceId": "57bfa7e8d35f492b950bf93c9d747a11",
  "deviceName": "Living room TV",
  "client": "Jellyfin Android",
  "appVersion": "2.6.3",
  "lastActivity": "2026-08-31T18:04:11Z",
  "remoteEndPoint": "192.168.1.44",
  "nowPlaying": "The Great British Bake Off"
}]
```

`masterUsername` is null for an account outside Homestead.

### `POST /plugins/homestead/admin/sessions/sign-out`

**Authorisation:** administrator.

```json
{ "userId": "a90f11cb-…", "deviceId": "57bfa7e8d35f492b950bf93c9d747a11" }
```

Signs out that one account on that one device. Both fields are required, so other profiles
on the same TV stay signed in. Returns `{ "signedOut": 1 }`. `400` if either is missing or
there's no such session.

### `GET /plugins/homestead/admin/library-art`

**Authorisation:** administrator. Homestead 1.1.20.

Safe library pictures (see [library artwork](library-artwork.md)): whether they are on (and
why not), the levels in use with their accounts, each library's picture per level with the
title it was made from, and the titles never used.

```json
{
  "enabled": true, "reason": null,
  "levels": [{ "key": "3f2a…", "ageLimit": 12, "accounts": ["Kids"], "blockedTags": [], "allowedTags": [] }],
  "libraries": [{ "id": "f137…", "name": "Movies", "textOnly": false,
    "pictures": [{ "level": "3f2a…", "hash": "0123456789abcdef", "text": false, "sourceId": "8e3c…", "sourceName": "…", "createdUtc": "…" }] }],
  "skipped": [{ "id": "…", "name": "…" }]
}
```

A picture is at `/Items/{libraryId}/Images/Primary?tag=hs-{hash}`.

### `POST /plugins/homestead/admin/library-art/regenerate`

**Authorisation:** administrator. Homestead 1.1.20.

`{ "libraryId": "f137…" }` remakes that library's pictures; `{}` remakes all of them.
Returns `{ "made": 3 }`. `400` while safe library pictures are off.

### `POST /plugins/homestead/admin/library-art/skip`

**Authorisation:** administrator. Homestead 1.1.20.

`{ "titleId": "8e3c…", "skip": true }` never uses that title in a safe picture again, and
remakes the pictures made from it; `"skip": false` allows it again. Returns
`{ "changed": true, "remade": 1 }`. `400` with no title.

### `GET /plugins/homestead/admin/config/export`

**Authorisation:** administrator.

The whole configuration, with the version and time.

```json
{ "exportedUtc": "2026-08-31T18:04:11Z", "pluginVersion": "1.1.23.0", "configuration": { "MaxProfilesPerUser": 5, "Mappings": [] } }
```

It includes every PIN, hashed. A four-digit PIN can be recovered from its hash quickly, so
keep the file as safe as a password.

### `POST /plugins/homestead/admin/config/import`

**Authorisation:** administrator.

The body is the `configuration` object from an export.

- **Dry run first** (Homestead 1.1.22): `?dryRun=true` changes nothing and answers `200` with
  what the import would do:

  ```json
  { "dryRun": true, "needsConfirm": true,
    "retire": [{ "id": "…", "name": "Sam" }],
    "change": [{ "id": "…", "name": "Kids", "fields": ["PIN", "libraries"] }],
    "add": [], "bringBack": [], "droppedMappings": [], "ignored": [] }
  ```

  `retire`: profiles on this server that the file leaves out. Their accounts are turned off and
  signed out, and the sign-in guard keeps refusing them. `change`: profiles whose row the file
  changes, and in what (`household`, `name`, `PIN`, `type`, `libraries`, `tags`, `limits`,
  `lockout`, `PIN skip on the home network`, `picture`, `menu`). `bringBack`: retired profiles
  whose row the file has; they are taken off the retired list and turned back on.
- **Confirmation** (Homestead 1.1.22): an import that would retire, add, change or bring back any
  profile, or change a setting, is refused with `409` and the same body as the dry run, unless the
  request has `?confirm=true&plan=<planHash>`, the `planHash` of the dry run that was shown. If
  the plan has changed since (a profile added in between, say), the answer is `409` with the plan
  as it is now and `"stale": true`; nothing changes. An import that changes nothing needs no
  confirmation. `add` and `bringBack` entries carry `account`, the Jellyfin account's name.
- **`settings`** in the plan (Homestead 1.1.22): the settings the file would change, in words
  (profiles per account, the profile limits for some accounts, the avatar library, picture uploads,
  picture quality, Who's Watching on start, the Starkfin look, titles never used in library
  pictures, Restricted profiles may request, the emergency disable code). A `bringBack` entry with
  `"staysOff": true` was turned off before it was retired: it is taken off the retired list but
  stays off.
- **Rows are checked** (Homestead 1.1.22). The whole file is refused (`400`, naming the account,
  nothing changed) for a row that would make an administrator a profile, or make a profile of an
  account that is the main account of other profiles (in the file or on this server); a new
  profile row for an account that isn't a profile account (one shown on the sign-in screen); a
  profile name the forms wouldn't take; tags or menu items over the form's bounds; or a PIN hash
  that isn't in today's form (an unsalted SHA-256 one from an old version, or PBKDF2 naming fewer
  than 100,000 or more than a million iterations). A name, tags, menu items or a PIN hash
  identical to what this server already holds for that account is never refused, so restoring
  the server's own copy always goes through. Rows are tidied as `/update` would: the colour, the lock-out minutes, tags and menu
  items, and no `http(s)` picture links. A row with no picture key keeps the one it has here.
- **The file's `RetiredProfileUserIds`** add nothing: accounts already retired here stay so, and a
  profile the file leaves out is in `retire`.
- **A dated copy first** (Homestead 1.1.22): before anything changes, the configuration file is
  copied to `homestead-backups/Jellyfin.Plugin.Homestead.<UTC time>.before-import.xml`, next to
  it, unless it is the same as the newest copy. The newest 10 are kept, and any younger than 7
  days; only the plugin's own copies are ever removed, and never the copy being restored. The
  response names the copy in `backup`. If the copy can't be written, the import is refused
  (`500`) and nothing changes. A save that fails puts the configuration in use back as it was
  (`500`); nobody is retired.

- **Sections:** profiles and the avatar library are each replaced whole. A section the file
  doesn't include is left alone. Devices and Homesteads in an older export are left out and
  listed in `ignored` (Homestead 1.1.19).
- **Field names** are matched ignoring case.
- **Profiles for users this server doesn't have** are dropped and named in the response.
- **The household PIN is kept** (Homestead 1.1.21): a main account's row that comes in with
  no PIN keeps the one it has on this server.
- **Refused, nothing changed** (Homestead 1.1.21): a file Homestead can't read (`400`; the server
  log says which field), and a file that would remove every profile on this server: no rows,
  `"Mappings": null`, or rows only for accounts this server doesn't have (`400`).
  An export reads back exactly: ids are read as Jellyfin's API writes them (without dashes).
- **Avatar library entries** are taken only with an id `admin/avatars` makes (12 hex
  characters); others are left out and counted in `droppedAvatars` (Homestead 1.1.0).
- **Devices** keep the limits a recorded device has: no blank or over-long id, names cut to
  64 characters, 200 per household. Those left out are counted in `droppedDevices`.
- **Profile rows** without a picture key get one, and their stored picture address is
  rewritten to carry it.
- **Household links** (`HomesteadGroups`, `CrossHouseholdEntries`) in an older export are left
  out and named in `ignored`. `homesteads` is always `0`.

```json
{ "mappings": 4, "droppedMappings": ["Sam"], "retiredProfiles": [], "broughtBack": [], "backup": "Jellyfin.Plugin.Homestead.20261216T002600123Z.before-import.xml", "devices": 0, "droppedDevices": 0, "droppedAvatars": 0, "homesteads": 0, "ignored": ["HomesteadGroups"] }
```

`400` if the body isn't a Homestead configuration. Nothing is changed then.

### `GET /plugins/homestead/admin/backups`

**Authorisation:** administrator. Homestead 1.1.22.

The dated copies the import saves in `homestead-backups`, newest first. Only files with the
plugin's own names are listed.

```json
[{ "name": "Jellyfin.Plugin.Homestead.20261216T002600123Z.before-import.xml", "savedUtc": "2026-12-16T00:26:00.123Z", "size": 18342, "readable": true, "households": 3, "profiles": 7 }]
```

`readable` is `false` (and the counts `null`) for a copy Homestead can't read.

### `POST /plugins/homestead/admin/backups/{name}/restore`

**Authorisation:** administrator. Homestead 1.1.22.

Restores a saved copy by importing it: exactly [`admin/config/import`](#post-pluginshomesteadadminconfigimport)
with the copy as the body. `?dryRun=true` answers with the preview and changes nothing.
Retiring, changing or bringing back a profile, or changing a setting, needs
`?confirm=true&plan=<planHash>` (`409` with the preview otherwise). A fresh copy of the configuration as it is now is saved first. Answers as the import.

`name` must be one listed by `admin/backups`, exactly: a name of the plugin's own form, found in
that folder. Anything else (a path, `..`, an absolute name, a file not in the listing) is `404`
"There's no saved copy by that name." and nothing is read. `400` for a copy Homestead can't read.

### `GET /plugins/homestead/admin/retired`

**Authorisation:** administrator. Homestead 1.1.22.

Retired profile accounts that still exist. `hasRow`: it has a profile row, so
[`bring-back`](#post-pluginshomesteadadminretiredprofileuseridbring-back) can bring it back.
Without one it can't: off the retired list it would be an account of its own, so import or
restore a configuration that has its row (which brings it back).

```json
[{ "id": "…", "account": "Bard_kids", "name": "Kids", "household": "Bard", "hasRow": true, "turnedOff": true }]
```

### `POST /plugins/homestead/admin/retired/{profileUserId}/bring-back`

**Authorisation:** administrator. Homestead 1.1.22.

Brings back a retired profile whose row is present again: takes it off the retired list and
turns its account back on (unless it was turned off before it was retired: it stays off). Its sign-ins stay revoked, so it is opened through its household
again. For accounts an import left that way before 1.1.22 (an import now brings them back
itself).

`204` done. `400` it is an administrator account (never a profile). `404` the account doesn't
exist or isn't retired. `500` the change couldn't be saved (it stays retired). `409` it has no profile row:
off the list it would be an account of its own, so import a configuration with its row first.

### `GET /plugins/homestead/admin/restricted-plugins`

**Authorisation:** administrator. Homestead 1.1.1.

Every installed plugin (Homestead and Jellyfin's built-in ones aside), and whether Restricted
profiles may make changes through it. A plugin installed later is listed, off.

```json
[{ "PluginId": "1f2e3d4c-5b6a-4789-8abc-def012345678", "Name": "Jellyfin Enhanced", "Version": "12.19.0.0", "Allowed": false }]
```

### `POST /plugins/homestead/admin/restricted-plugins`

**Authorisation:** administrator.

```json
{ "PluginId": "1f2e3d4c-5b6a-4789-8abc-def012345678", "Allowed": true }
```

`204`. Saved at once.

### `POST /plugins/homestead/admin/retry-injection`

**Authorisation:** administrator.

Checks again whether the script is reaching browsers, and takes any tags an older version left
in `index.html` back out. Returns the same status fields as `GET /admin/mappings`.

### `POST /plugins/homestead/admin/set-profile-limit`

**Authorisation:** administrator.

```json
{ "userId": "8e3cdfa5-79a8-4bb9-bd9a-0e96b7dc974a", "maxProfiles": 8 }
```

`maxProfiles` is 1 to 20, or null to use the server-wide limit again. `400` if it's out of
range.

### `GET /plugins/homestead/admin/audit-logs`

**Authorisation:** administrator.

Recent switches.

```json
[{
  "timestamp": "2026-06-12T20:52:00Z",
  "masterUsername": "john",
  "targetUsername": "Kids",
  "deviceName": "Chrome",
  "client": "Jellyfin Web",
  "ipAddress": "192.168.1.50"
}]
```
