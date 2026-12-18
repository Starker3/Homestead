# How Homestead differs from Bonfire today

Homestead is based on [Bonfire](https://github.com/AHouseOfBards/Bonfire-JellyProfiles) 1.7.5
by AHouseOfBards (MIT). It has its own name, plugin id (so Jellyfin treats it as a
different plugin), routes (`/plugins/homestead/...`) and settings file. It is not a drop-in
replacement for Bonfire. Don't run both: each puts a profile screen on the page.

## Platform

- Jellyfin 12.4 only (.NET 10). It installs from its own plugin catalogue and never updates
  itself.
- Bonfire users' settings, PINs and profiles can be read in once at first start
  (`Auth/UpstreamProviderMigration.cs`).

## Sign-in and security

- Only a household's main account opens profiles, and only its own. A profile's token can
  reopen that profile and nothing else.
- A PIN never produces a Jellyfin session. A profile PIN only works after the main account
  has signed in with its password on that device.
- A profile account gets a strong random password. It can't sign in by name, Quick Connect
  or forgot-password, and its password can't be changed or reset.
- Households are not linked. Opening another household's account or profile is refused.
- PINs are exactly four digits. Wrong guesses are limited, for a profile's own PIN and for
  the household PIN separately. The household PIN can be changed but not removed, and is
  reset with the main account's password.
- Skipping a PIN on the home network is an administrator setting, off by default.
- Administrator accounts can't have profiles.
- Settings import shows what it would change first, needs a confirmation of exactly that,
  and saves a dated copy of the configuration beforehand.

## Parental controls

- Age limit, libraries and tag filters are applied by Jellyfin on the server, so they hold
  in every app.
- A profile with an age limit below R18 also blocks unrated items of every type.
- Restricted profiles use only what is allowed: their own playback, subtitles, audio and
  picture. The main account changes the rest with "Change Kids' settings".
- Library pictures for age-limited profiles are made only from titles that profile may open,
  so a card never shows something the profile can't play.
- Restricted profiles can request through Seerr only if an administrator turns it on.
- Profiles follow the main account's audio settings unless they set their own.

## Households and devices

- Up to 20 profiles per account (default five), with a server-wide limit and a per-account
  limit.
- A member can change its own picture without the household PIN.
- Home Assistant can read the profile list with an API key.

These need an app that uses Homestead's API (today, the Starkfin apps); Jellyfin's own
apps don't:

- A household's main account can play on and control the TVs signed in to its profiles,
  without Jellyfin's "Allow remote control of other users", and can switch a TV to the
  main account's profile when that TV's profile can't play a title.
- A phone can type the PIN for a TV that is holding a play.

## Look and avatars

- Screens use round profile pictures, a PIN pad and rounded panels, and take their colours
  from the Jellyfin theme in use (or the Starkfin look, if an administrator chooses).
- Avatars are the Starkfin cartoons plus pictures uploaded for the whole server. The
  cartoons are not MIT licensed (see ARTWORK.md).
- Six languages: English, Catalan, French, Polish, Spanish, Turkish.

## Settings page

Administrators get a list of retired profiles (with Bring back), saved copies of the
configuration (with Restore), and export and import.
