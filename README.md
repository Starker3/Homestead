# Homestead for Jellyfin

Household profiles for Jellyfin. One account holds several people, each with their own
watch history, library access and parental controls.

Homestead is for **Jellyfin 12.4 only** (.NET 10). It doesn't run on Jellyfin 10.11 or 12.0.

It is made alongside [Starkfin](https://starkfin.app), a Jellyfin app for Apple TV, iPhone
and iPad, and works the same way there. The documentation is at
[starker3.github.io/Homestead](https://starker3.github.io/Homestead/).

![Who's Watching: round profile pictures for a household](images/profile-selector.png)

## Features

- **Up to 20 profiles per account.** The default is five. Administrators can change the
  limit for the whole server or for one account.
- **Parental controls the server enforces.** Library access, rating limits and tag
  filters are applied by Jellyfin itself, so they hold in every app, including apps that
  can't show the switcher. Rating limits use your server country's ratings.
- **PINs.** Lock any profile with a four-digit PIN. Skipping it on your home network is off
  until an administrator allows it.
- **Full and Restricted profiles**, as in the Starkfin apps. A Full profile can change
  settings, manage profiles and approve Quick Connect with the household PIN. A Restricted
  profile changes only its own subtitles, audio and picture, on the server and in every app;
  other plugins are read-only for it unless you allow them. The main account changes its
  other settings with **Change Kids' settings**.
- **Device limits.** Keep a profile to the devices you choose.
- **One household per account.** Households can't be linked, and no account can open
  another household's profiles. See [linking households](docs/sharing.md).
- **Avatars.** Starkfin's 48 built-in cartoons (the same as in the Starkfin apps), plus
  any pictures you upload for the whole server.
- **Safe library pictures.** Age-limited profiles see library cards made only from titles
  they may open; other folder collages aren't shown to them.
- **Matches your Jellyfin theme.** Homestead's screens take their background and accent
  from the Jellyfin theme in use, light or dark. An administrator can turn on **Always use
  the Starkfin look** instead.
- **Switch profile one click away.** It's the first item in Jellyfin's user menu, and on
  Jellyfin's Settings page, with an optional "Who's watching?" screen on startup.
- **Six languages.** English, Catalan, French, Polish, Spanish and Turkish, following the
  language set in Jellyfin. [Add yours](Web/i18n/README.md).

![The create-profile form, in rounded panels](images/create-profile.png)

## Install

Homestead installs from its own plugin catalogue.

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (on some versions,
   **Dashboard → Plugins → Catalogue**, then the settings button) and add a repository:
   - Name: `Homestead`
   - URL: `https://starker3.github.io/Homestead/manifest.json`
2. Open the **Catalogue**, choose **Homestead** and install the latest version.
3. Restart Jellyfin. In **Dashboard → Plugins**, check that Homestead is at the new version
   and Active. On Docker, restart the container.

New versions appear in the catalogue. Homestead doesn't update itself: install the new
version from the catalogue when you're ready, then restart Jellyfin.

Each release's zip (`Jellyfin.Plugin.Homestead_<version>.zip`) is also on the
[releases page](https://github.com/Starker3/Homestead/releases) if you'd rather install by
hand: stop Jellyfin, unzip it into a new folder under `plugins/` (delete the old Homestead
folder first) and start Jellyfin.

Don't run Homestead and Bonfire together: both put a profile screen on the page. Homestead's
settings are kept in `plugins/configurations/Jellyfin.Plugin.Homestead.xml`; don't delete
that file when upgrading. If the switcher doesn't appear, see
[troubleshooting](docs/troubleshooting.md).

**Before you uninstall Homestead, delete the profile accounts** (Dashboard → Users, or
each profile's delete in Homestead). Without the plugin nothing stops a profile account
from signing in on its own.

## Households and administrators

Administrator accounts can't have profiles. Sign in with the account that will be the
household's main account: a profile is entered by switching from its main account, so an administrator's
rights would pass to its profiles. The Starkfin apps never offer Add profile to an
administrator either.

## Security model

Each profile is a real Jellyfin account, so its limits are Jellyfin's own and hold in every
app. On top of that, the server enforces Homestead's rules:

- **Only the main account opens profiles.** A profile is opened from a device where the
  household's main account signed in with its password. A profile can never get into the
  main account or a sibling.
- **Profiles never sign in on their own.** No name and password, no PIN sign-in, no Quick
  Connect approval or password reset. A Full profile can approve Quick Connect only through
  Homestead, with the household PIN.
- **PINs are checked on the server**, with limits per address and per account.
- **A Restricted profile changes only what it's allowed to**, decided by whose code handles
  the request: Jellyfin's own features from a short list, any other plugin read-only unless
  an administrator allows it.
- **A turned-off main account turns its profiles off.**
- **Pictures are served only at the address Homestead gives out**, which carries a random
  key.

The details, and what is not a security boundary, are in [Security](docs/security.md).

## Apps

**Full support:** Jellyfin Web, Jellyfin for Android, Jellyfin for iOS (iPhone and iPad),
Jellyfin Media Player, LG webOS 4.5 and later, and Samsung Tizen
([one-time setup](docs/troubleshooting.md#samsung-tizen)). The Starkfin apps show
Homestead's profiles natively.

Apps sign the main account in with its password and open profiles from there. Details for
every app are in [Apps](docs/clients.md).

## Documentation

- [Linking households](docs/sharing.md)
- [Library artwork](docs/library-artwork.md)
- [Apps and what works on each](docs/clients.md)
- [Security](docs/security.md)
- [Limitations](docs/limitations.md)
- [Troubleshooting](docs/troubleshooting.md)
- [Changelog](CHANGELOG.md)
- [Developer API](docs/developer-api.md)

## Contributing

Issues and pull requests are welcome. Most development happens in a private repository,
and each release is published here, so a pull request is merged there and comes back with
the next release. See [CONTRIBUTING](.github/CONTRIBUTING.md) for how to build and test.

## Credit

Based on [Bonfire](https://github.com/AHouseOfBards/Bonfire-JellyProfiles) by
AHouseOfBards (MIT). How Homestead differs: [HOMESTEAD-CHANGES.md](HOMESTEAD-CHANGES.md).

## License

The code is MIT licensed. See [LICENSE](LICENSE), which keeps AHouseOfBards' copyright line.

The built-in avatars are Starkfin artwork, all rights reserved, and not MIT licensed: see
[ARTWORK.md](ARTWORK.md).
