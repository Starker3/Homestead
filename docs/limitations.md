# Known Limitations

## Profiles are managed from the home screen

Create and edit profiles from the switcher, not the admin dashboard.
**Dashboard → Plugins → Homestead** holds the server-wide settings, the avatar library,
PIN resets and the emergency disable code.

## Emergency disable code

Turns Homestead off until Jellyfin restarts. It's for when Homestead has made the web
interface hard to use, including the page you'd need to uninstall it.

Set one under **Dashboard → Plugins → Homestead → Advanced**. To use it, enter it on any
Homestead screen or press `Ctrl+Shift+B`. It's off until you set one.

Things to know:

- It does **not** unlock other profiles or loosen any parental controls.
- It **does** skip the profile screen. On a device signed in to a main account, anyone
  with the code gets that account.
- No password is asked for, so make it long. It allows five tries an hour per address,
  and every use is logged.
- If Homestead's script doesn't load at all, the code can't run. Restart Jellyfin or delete
  the plugin folder instead.
