# Security

Some of what Homestead does is enforced by the server and holds against anyone. Some of it
only works against people who aren't trying to get around it. This page says which is
which.

## Enforced by the server

These hold in every app and can't be turned off from a browser.

- **What a profile can see.** Library access, parental rating and tag filters live on
  the profile's Jellyfin account. So does every restriction an administrator put on the
  main account, such as remote access, schedules, bitrate, downloads and Live TV. A profile
  never gets more than its main account. A profile with a rating limit below R18 also
  blocks unrated items of every type. A rating lowered outside Homestead takes that block
  at the profile's next switch or sign-in.
- **PINs.** Every switch and sign-in checks the PIN on the server.
  - The switcher allows 5 wrong PINs per 15 minutes from one address.
  - Every PIN check, wherever it is typed, shares one allowance per account: 5 wrong tries
    per 15 minutes and 20 per day, from all addresses together. A right PIN starts the count
    again (both the 15-minute and the daily one), so the daily limit is 20 wrong tries in a row
    rather than 20 in a calendar day.
  - 1.1.10: a Full profile typing the household PIN (Change Kids' settings, Quick Connect)
    spends its own allowance, so it can't use up the main account's for the day.
  - 1.1.22: that allowance is for the household PIN only. Opening the profile itself doesn't
    refill it; only a right household PIN or a household-PIN reset does. All of a household's
    profiles together also get 20 wrong household-PIN tries per day; that count starts again with
    a right household PIN from anyone in the household, the main account typing its own PIN
    included (the same rule as above: a right PIN starts the count again), or a reset. An allowance starts
    again only after a PIN was actually checked and was right, never when no PIN was needed or
    it was skipped on the home network.
  - 1.1.22: wrong PINs and refusals for too many are written to the server log (whose PIN,
    who typed it and from where; never the PIN).
- **Only the main account opens profiles.** `/switch` and `/verify-pin`
  refuse a profile's token for anything but itself, whatever PIN it sends. A profile can
  reopen itself (with its own PIN, if it has one) but never get into its main account or
  a sibling.
- **Configuration import and Jellyfin's own configuration save** (1.1.22). An import shows what
  it would do first (a dry run). Retiring, changing or bringing back a profile needs a
  confirmation, and a dated copy of the configuration is saved before anything changes. A
  retired profile whose row an import brings back is turned back on (unless it was off before
  it was retired). An import never makes an administrator, or another household's main account,
  a profile, and takes only PIN hashes in today's form. Jellyfin's own
  `POST /Plugins/{id}/Configuration` changes nothing of Homestead's (ignored and logged).
- **Other households.** Opening another household's account or profile
  is refused (`401`). Households can't be linked.
- **The household remote.** Only a household's main account can list and control the TVs
  signed in to its own profiles, and only those without a PIN of their own: a profile with a
  PIN stays private, as it was when opening it needed that PIN. Each command is checked against the TV's session at that
  moment, other households' TVs answer as if they don't exist, and a Play of anything the TV's
  profile can't see is refused before the TV hears of it. A profile controls only its own TVs,
  through Jellyfin.
- **Switching a TV from the phone.** Only a household's main account can ask one of its TVs
  to switch, and only to the main account itself. The TV acts only on a request Homestead
  confirms, from its own device and profile, and a PIN typed on the phone is checked with the
  same limits as every other PIN; the approval it gives can be used once, by a device signed in as the TV's profile
  that names the TV's device id, within the minute.
- **The PIN for a held play.** A TV holding a Play for a PIN says which PIN it waits for.
  Only that profile, or its household's main account, can see the held play or type its PIN
  on the phone, and the household PIN only the main account (a profile's token never guesses
  it). The held play is tied to the device its token belongs to. The household PIN and a
  profile's own PIN are checked with the same limits as
  every other PIN, a PIN only the TV can check is never taken, and the approval is used as a
  switch's is: once, by that TV, within the minute.
- **Audio settings follow the main account.** Homestead writes only "Play default audio
  track" and "Preferred audio language" to a profile, and only while the profile hasn't
  changed them itself.
- **Switching from a profile.** In the web switcher, as in the Starkfin apps: once the main
  account has signed in on a browser, its session is kept there, and while a profile is in
  use Who's Watching offers every profile, with each profile's PIN, and the main account
  with the household PIN. The kept session is signed out at Jellyfin's sign-in screen. On a
  browser where the main account never signed in, the switcher shows only that profile and
  **Sign in to the main account**, which needs the main account's password. Either way the
  server opens a profile only for its own main account's session.
- **The kept main session is locked while a profile is in use** (1.1.11). On the web, once
  a profile is opened, the server locks the browser's kept main-account session: it can only
  bring back Who's Watching. Typing the household PIN on Who's Watching unlocks it for a short
  time, for Manage Profiles. For the strongest protection, set a household PIN and leave
  skipping PINs on the home network turned off.
- **Who's Watching after 4 hours away.** As in the apps, the web shows it again after 4
  hours with no use, never while something is playing; a profile with a PIN also locks after
  its own idle time.
- **Quick Connect.** Only the main account and **Full** profiles approve a code, for their
  own account, through Homestead, with the household PIN, and the new device's sign-in is let
  through once, on a device the profile is allowed on. Restricted profiles can't, and
  Jellyfin's own approval stays refused for every profile.
- **Restricted profiles use only what's allowed** (1.1.1). On the server, in every app: in
  Jellyfin's own features, playback, watched, favourites, resume points, its subtitle and audio
  settings and its picture; everything else it would change is refused (display and Home
  settings, its password, Quick Connect, playlists). Through any other plugin it can read but
  not change anything, unless an administrator allows that plugin on Homestead's settings page.
  A request through Jellyfin Enhanced's Seerr proxy is refused this way.
- **Change Kids' settings** (1.1.1). The main account or a Full profile, with the household PIN,
  can open a short session as a Restricted profile that may change what an ordinary account
  can. It is on a device of its own, ends after 15 minutes unused or an hour in any case, on
  Done, when the browser closes (the server ends it 15 minutes later), when the profile
  changes type or household, and at a server restart. It is never an administrator.
- **Profiles and passwords.** A household profile never sees Jellyfin's password section,
  and the server refuses a profile's password change or reset for everyone.
- **No PIN sign-in.** A PIN never signs anyone in through Jellyfin's own
  sign-in. The "TVs & Apps" feature is removed.
- **A profile being created.** Jellyfin saves a new account before Homestead can give it a
  password, so for a moment a new profile's account has none. Its temporary name
  (`homestead_tmp_` and 32 random characters) is refused at every sign-in, Quick Connect and
  password route, before and after Jellyfin runs, and once the profile is saved its account
  is signed out everywhere.
- **A turned-off main account turns its profiles off.** Turning a main account off in
  Dashboard → Users signs its profiles out everywhere and refuses any request made with a
  profile's token (`403`, `main-account-disabled`) until it is turned back on. Quick Connect
  approvals and held plays stop with it.
- **Every Homestead route needs a sign-in** (Jellyfin's own authorization rules), except the
  few a browser or TV must reach without one: the script, its translations, pictures,
  the avatar library's pictures and the emergency disable code.
- **Pictures need their address.** A profile's picture is served
  without a sign-in, because an image request carries none, but only with the random key in
  the address Homestead hands out (`?k=`). An account id alone, which any account can list,
  answers 404.
- **Uploads are what they say.** A picture must be PNG, JPEG, GIF or WebP, its bytes must
  start with that format's own signature, and it is served with `nosniff`.
- **No device records** (1.1.19). Homestead keeps no list of devices and no per-profile
  device limits any more, so nothing a request names about a device is stored.
- **What a profile's form may hold** (1.1.10). Tags (100 each, 100
  characters), libraries, extra menu items (60), names, ratings, picture addresses and PINs
  are bounded on `/create` and `/update`, and a picture request is held to the picture size
  the administrator set. Only an account that may have a household gets a Homestead row:
  an administrator outside a household is refused.
- **Pictures are uploads or avatars** (1.1.10). A picture is an upload, a built-in or library
  avatar, or the account's Jellyfin picture. Links to other sites are refused, and links an
  older version stored are removed at start-up (the letter shows instead).
- **Resetting the household PIN** (1.1.10). The main account's password is checked against
  its stored hash, as Jellyfin's own provider does, without signing in, so a wrong password
  never counts toward Jellyfin's account lockout (which would turn the main account and every
  profile off). Homestead counts the tries itself: 5 in 15 minutes per household. An account
  of another sign-in provider (LDAP and the like) is still checked by Jellyfin's sign-in.
- **Administrator routes** answer `403` to a signed-in account that isn't an administrator
  (1.1.10; it was `401`, which reads like an expired session).

## Not a security boundary

- **Who can use up a switch request.** A device signed in as the TV's profile that names the TV's device id could use up or decline the request first. That only blocks the switch; it never approves one.
- **A main account with no PIN.** In Homestead no profile can switch into it.
  Give it a PIN anyway, so a device left on the main account's picker is protected.
- **"Your home network".** This is whatever Jellyfin counts as local. Behind a reverse
  proxy that isn't listed under **Dashboard → Networking → Known Proxies**, every visitor
  looks local. So skipping a PIN on the local network is **off** until an administrator
  turns it on under Dashboard → Plugins → Homestead, and a profile's own bypass setting
  has no effect before then.
- **The profile screen.** It's a screen, not a lock. Anyone at the browser can do what
  the signed-in profile can do. 1.1.10: Who's Watching on start and the 4-hour check apply on
  every page but signing in and choosing a server (before, a deep link or an address that
  merely contained "plugin" or "configuration" skipped them), but the browser still holds the
  session in use.
- **The main account's session while it is in use.** While the main account itself is the
  session in use, it is a full session, as any signed-in account's is. Sign out of Jellyfin on
  a shared computer you don't trust.
  "Change Kids' settings" keeps no second copy of the session to return to (1.1.10), and its
  Done goes back to the main account's session without a PIN, as the owner decided.
- **Plugin reads.** A Restricted profile may make any GET, HEAD or OPTIONS request, other
  plugins' included: the guard treats them as reads. A plugin that changes something on a
  GET, or has an action that answers any method, can be used that way by a Restricted
  profile. Jellyfin's own features use the right methods; plugins vary. If a plugin you
  install does, don't install it on a server with Restricted profiles, or ask its author.
- **Extra menu items' names.** The names in Edit Profile's Extra menu items are what the
  household's browsers reported, so a household member could report one item under another's
  name. Each row also shows the item's plugin and its key, which are what is allowed. Showing
  an item never lets the profile change anything the guard refuses.
- **The Samsung Tizen loader** (1.1.10). It loads Homestead's script only after a sign-in,
  only from the server signed in to, and never over plain `http` from an address outside
  your home network. The script runs with the app's stored sign-ins, so the television
  trusts the server it signs in to: sign in only to servers you trust, over `https` when
  they're outside your home network.
- **The emergency disable code's limit.** Twenty wrong codes an hour from outside your home
  network stop it for everyone outside until the hour passes or Jellyfin restarts. From the
  home network it still works (1.1.10), with its own limit per address.

## For administrators

- **Configuration export.** It contains every PIN, hashed. A four-digit PIN can be
  recovered from its hash in seconds, so keep the file safe like a password.
- **Emergency disable code.** It turns Homestead's profile screen off in every web browser,
  for every account on the server, until Jellyfin restarts. Each browser stays on the account
  it's signed in to: one signed in to a main account then opens that account without the
  profile screen (and without its PIN); one signed in to a profile stays that profile. It opens
  no other profile, and the Starkfin apps and the limits Homestead sets on the server are
  unaffected. Make it long.
- **Device and app names** on the Homestead settings page can be set by any account in a
  household. The page shows them as plain text, cut to 64 characters. If you build tools
  on the API, do the same.
- **Accounts moved off upstream Bonfire's PIN provider** that had no password are given a
  random one at start-up, so they can't be opened with an empty password. The log names
  them; set a new password in Dashboard → Users if one should sign in.
