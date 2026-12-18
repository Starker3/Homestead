# Apps

Apps that load the web client from your server get the full switcher. Other apps sign the
main account in with its password and open profiles through Homestead's API.

**Homestead:** a PIN never signs anyone in on its own. Other apps' sign-in screens don't
list the profiles, and Quick Connect isn't skipped. See [Security](security.md).

## Full support

The switcher, profile management and avatars. (Shared Homesteads are turned off in Homestead.)

| App | Notes |
| --- | --- |
| Jellyfin Web | Desktop and mobile browsers. |
| Jellyfin for Android | |
| Jellyfin for iOS | iPhone and iPad. |
| Jellyfin Media Player | Windows, macOS, Linux. |
| LG webOS | webOS 4.5 (2019 sets) and later. |
| Samsung Tizen | Needs the Homestead loader added once. See [Samsung Tizen](troubleshooting.md#samsung-tizen). |

## Profile sign-in and apps with no user list

Removed in Homestead. Sign the main account in with its password; the app then
opens profiles with the main account's token and the profile's PIN.

## Not supported

| App | Why |
| --- | --- |
| Moonfin | No profile picker. |
| Infuse | Has no Jellyfin user list. |
| Apps with a fixed user list | Nothing for Homestead to add to. |

Any other app is untested, not known to be broken.

Parental controls are enforced by the server, so they hold in every app, including the
ones on this list.

## Reporting an app

Open an issue with the app name and version, whether your profiles appeared, and the
server log lines starting with `ProfilesPlugin:` from that attempt.
