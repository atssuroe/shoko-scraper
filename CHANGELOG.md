# Changelog

## 2.0.4

- Fixed: since 2.0.3, a burst of work for the worker (turning artwork on, a rebuild at startup) gave each batch of 20
  shows its own copy budget, so a large library could copy many times *Max MB per pass* at once. A wake-up now shares
  one budget across its batches, and syncs each show once.
- Fixed: an episode still copied because its main still was not written (someone else's file in the way, an excluded
  path, a failed copy) was reported as a hard-link failure, with a "hard links do not work" warning for a folder where
  they do.
- Fixed: when Shoko failed to schedule an image download the plugin asked for, the failure was silent and the image
  waited a day; it is now logged and asked for again on the next pass.
- Fixed: an artwork error was only logged; it now counts as a failure of the show on the dashboard.
- fanart.tv: after the keys are refused (401/403), no more requests are sent with them until they change or an hour
  passes.

## 2.0.3

- Fixed: when another show's video arrived in a subfolder of a show's folder (moved there, or newly matched), the show
  was not looked at again, so its show files stayed in a folder it now shares. Changes in a folder now also re-check
  shows with files in the folders above it, and a newly matched video dirties its folder.
- Fixed: the per-series dry-run audit ignored *Managed folders* and *Exclude paths*, so it could show writes a real
  pass skips. It now applies them, and names episode stills by file name on Windows too.
- Fixed (Absolute numbering): an episode added within 10 minutes of the show's last pass was skipped until the next
  change; the count is now redone when an episode is missing from it.
- Fixed (Absolute and AniDB numbering): a file holding a special and a regular episode got no episode still.
- Faster on large libraries: each batch reads a managed folder's videos once instead of once per show, and only the
  videos near a show are checked; a rebuild no longer resolves a show's files once per batch it appears in; and the
  worker syncs a burst (after a settings change) 20 shows at a time, saving progress between batches and retrying only
  a batch that failed.

## 2.0.2

- Fixed: on a new install, the first start wrote the whole library a few seconds after Shoko started, before Dry run
  could be turned on. Turning artwork on by default no longer counts as a settings change that re-renders everything.
- Fixed: *Rebuild all* and the library audit reached most shows twice. A rebuild under-reported what it wrote, and an
  audit could count a show's images against the copy budget twice and report them as waiting.
- Fixed: a show synced while a rebuild or audit ran used, and could run out, the bulk run's copy budget. It now has
  its own.
- Fixed: one sidecar or image that could not be read (held open by a media server on Windows, no permission) stopped
  the whole batch, rebuild or purge. It is now left as is, reported, and tried again next time.
- Fixed: when a pass failed or was cancelled partway, files written by earlier shows could be left out of the ledger
  and later reported as someone else's.
- The plugin page serves Shoko's images only as JPEG, PNG, WebP, GIF, AVIF or BMP, with `nosniff`; anything else
  (an SVG) downloads instead of opening.

## 2.0.1 (2026-12-03)

- The plugin has a logo: Shoko shows its icon and thumbnail in the plugin list and the plugin browser.

## 2.0.0 (2026-12-03)

Shoko Scraper 2.0 copies the artwork Shoko has downloaded next to the media, and can number episodes three ways.

- **Artwork.** With *Write artwork* on, posters, backdrops, logos, banners, season posters and episode stills are
  copied next to the media under names Plex, Jellyfin and Kodi read. They follow the art source (Shoko, TMDB or
  AniDB) and Shoko's preferred images, update when Shoko gets a new image, and never overwrite a file the plugin did
  not write. Missing images are requested from Shoko, at most once a day each. A large library fills in over several
  passes (200 MB each by default).
- **Off after an upgrade.** Artwork stays off until you turn it on, so updating never starts copying unasked; a new
  install starts with it on. Set up the servers first (README, *Artwork*): Plex *Use local assets* on, Jellyfin *Save
  artwork into media folders* off.
- **Episode numbering:** TMDB seasons (as before), absolute, or AniDB (each AniDB entry its own show, in the NFO
  files; Plex keeps TMDB seasons).
- **fanart.tv** banners (and optionally logos, backgrounds, posters) for TMDB shows and films, with your own key.
- **Images view** on the plugin page, with banners, which Shoko's own Images tab does not show.
- **Purge artwork**; *Purge all* now removes images too.
- **Going back:** 1.3 to 1.5 leave copied images alone; before 1.3 the ledger is set aside once artwork has been
  written. Use *Purge artwork* before going back below 1.3.

## 1.7.0

- *Rebuild all* with artwork shares one copy budget across the whole run and hands the rest to the worker, which
  continues 30 seconds later; before, a rebuild could leave a show's remaining art until its next change.
- The library audit report counts artwork to copy, waiting for Shoko, and missing.
- README: what happens when going back to an older version.

## 1.6.0

- Artwork written by the worker (off after the upgrade): image events, download requests, copy budget, dashboard
  counters, *Purge artwork*.

## 1.5.0

- Episode numbering setting: TMDB seasons, absolute, or AniDB.

## 1.4.0

- The dry-run audit shows each file's number in all three numberings.
- `season.nfo` carries an AniDB ID only when the season is exactly one AniDB entry.

## 1.3.1

- Artwork preview: a show's poster is the TMDB show's; an AniDB entry's picture is a season poster.

## 1.3.0

- Artwork preview in the dry-run audit, and the *Artwork* settings.

## 1.2.0

- *Images* view on the plugin page, with banners.

## 1.1.2

- Fixed: a route parameter named `{action}` broke Shoko's route table while the plugin was installed.

## 1.1.1

- Errors in the plugin's API are logged with the request and shown on the page.

## 1.1.0

- First public release: `.plexmatch` and NFO sidecars, the plugin page and dashboard, and the fanart.tv image
  contributor.
