# Library Artwork

Jellyfin picks a library's tile picture from what's inside it, so a Kids profile can see
a Movies tile showing a film it can't open.

## Safe library pictures (1.1.20)

A profile with an age limit, or with blocked or allowed tags, sees a library picture made
only from a title it may open, with the library's name on it, in Jellyfin's own style.
Profiles with the same limits share one picture per library.

- **Which title:** under 18, only titles with a recognised rating. At 18 and over, a rated
  title first, then an unrated one. Never a collection.
- **No suitable title:** the library's name on a dark background. Music, playlist and
  collection libraries always show the name.
- **Who keeps Jellyfin's picture:** adults, and accounts limited only by which libraries
  they see.
- **When pictures are remade:** after each library scan when one is missing, more than 7
  days old, or no longer suitable (for example, its title was re-rated), and every week
  (Scheduled Tasks, "Homestead: safe library pictures").
- **Settings page → Library pictures:** each library's picture for each level and the title
  it came from, **Remake**, and **Never use this title**.

This works in any app that shows Jellyfin's library pictures (Jellyfin web, Android TV,
Swiftfin, Starkfin-other). If Homestead finds Jellyfin's image routes changed at start-up,
it turns this off and age-limited profiles see library tiles without a picture.

## Restricted profiles: folder pictures

Homestead also hides the pictures Jellyfin makes for folders (a library's
collage, a genre's, a collection's) from accounts with content restrictions: the server
leaves them out of what it sends those accounts, so apps show the folder's icon instead.

**Libraries (1.1.20).** A library's own picture address answers by who asks: an age-limited
account gets its safe picture, and a request that doesn't say who it is for gets the
library's name, unless it carries Jellyfin's real tag for the picture, which only accounts
without content limits are given. An account that gained limits recently may still have Jellyfin's
real picture in its app's cache until the app refreshes.

**Known limit (other folders).** For genres, collections and other folders, only what Jellyfin
lists changes. Jellyfin serves those pictures without asking who wants them, so someone who
knows such a folder's id can still open `/Items/<id>/Images/Primary` and see its picture. Safe
pictures for those are planned.
