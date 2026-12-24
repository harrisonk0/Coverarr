# Coverarr

**Artwork and descriptions when you browse, without a bulk metadata backfill.**

Coverarr is a third-party Jellyfin server plugin. It adds TMDB metadata to blank fields for items that already exist in your library. It does not add virtual titles, provide streams, replace playback sources, or write metadata to the library database. Remove it and Jellyfin goes back to returning its original data.

![Illustration of a blank poster and synopsis filling in on demand](docs/overview.svg)

## Compatibility

- **Jellyfin 12.4.0**, target ABI `12.4.0.0`, .NET 10. Earlier versions and other Jellyfin/database layouts are not supported by this release. Check Jellyfin's Dashboard version before installing.
- Coverarr uses Jellyfin's SQLite database in read-only mode to check item identity. The first release assumes the stock 12.4 layout; a mismatch leaves Jellyfin's original response alone. No schema changes are made.
- It works with existing movie, show, season and episode items. Local `.strm` entries are opt-in. Coverarr never opens the contents of those files.
- Client support depends on which Jellyfin endpoints and artwork types a client uses. Swiftfin's movie/show search and library grid use the covered item-list route. A client that uses a different route may show the original placeholders.

## Install

1. In **Dashboard → Plugins → Repositories**, add a repository called **Coverarr** with this manifest URL:
   ```text
   https://raw.githubusercontent.com/harrisonk0/Coverarr/main/manifest.json
   ```
2. Find **Coverarr** in the plugin catalog, install it, and restart Jellyfin. Use the release ZIP for a manual install if the catalog is unavailable: extract it to its own directory under the Jellyfin `plugins` folder, such as `Coverarr_0.1.0.0`. Do not copy it over another plugin.
3. Give the Jellyfin process your own **TMDB v3 API key** as `COVERARR_TMDB_API_KEY`. Restart Jellyfin after changing its environment. Alternatively, Coverarr can use a custom `TmdbApiKey` already set in the installed TMDb provider's configuration. A TMDB v4 read-access token is not a v3 API key. Do not put credentials in an issue, screenshot, or source file.
4. Open **Dashboard → Plugins → Coverarr**, enter one absolute library folder per line as seen by the Jellyfin process (for a container, use its mounted paths), then enable the overlay and save. The whole filesystem root is not accepted. Coverarr starts disabled and won't request metadata until you opt in and provide a folder.
5. Browse an item with missing artwork or open its details. A suitable match may take a moment on a cold request. An ambiguous item, a busy provider queue, or unavailable artwork can leave a placeholder. Existing metadata and artwork win.

Disable the overlay in its settings any time. Uninstalling or changing the Jellyfin process environment needs a Jellyfin restart. No library cleanup or metadata restore is needed.

## What can fill in?

| Surface | On-demand fields |
| --- | --- |
| Movie and show details | Synopsis, title artwork, backdrop, logo, landscape thumb, tagline, genre names, original title, TMDB audience rating |
| Movie and show grids and search via `Items` | Missing primary poster and backdrop |
| Latest, Next Up, Resume, similar items | Missing artwork on recognised item-list responses |
| Seasons and episodes | Season poster, episode still and missing synopsis |

A landscape thumb is a smaller backdrop, not a separate banner. Coverarr does not fabricate people or studio links, edit age classifications or watch history, add artwork to live-TV guide entries, or implement Jellyfin's legacy Search Hints route.

## How requests work

- Jellyfin resolves the item and its user access first. Coverarr changes only the relevant blank fields on the response, keeps the original item ID, and checks title/year against TMDB. Episodes must also match the existing show, season and unique episode number. Conflicting IDs and ambiguous hits are refused. Locked items are excluded.
- A grid can advertise artwork without contacting TMDB. An image request uses a temporary random tag bound to the specific item and image type; the image fallback runs only when Jellyfin returns 404. It does not hand a TMDB URL to the client. An image tag is a short-lived capability, so don't publish URLs containing one; keep Jellyfin behind your normal access controls.
- Only the TMDB API and image CDN receive requests. They may learn the titles or images requested and the Jellyfin server's IP. Jellyfin account credentials, paths, stream URLs and playback data are not sent. There is no separate telemetry service.
- Requests share a 1.55-second minimum start interval. In-memory caches and queues are bounded. Jellyfin's ordinary response wins on error or deadline; there are no metadata writebacks, no library scans, and no cache files to clean up. This is meant for normal browsing, not a bulk indexer.

## Build and test

Requires the .NET 10 SDK and Python 3 for release packaging.

```sh
dotnet restore src/Coverarr.csproj --locked-mode
dotnet build src/Coverarr.csproj -c Release --no-restore
dotnet run --project tests/Coverarr.Checks.csproj -c Release
python3 scripts/package.py
```

The build uses the public Jellyfin 12.4 packages and the SQLite library already supplied by Jellyfin. `scripts/package.py` creates a deterministic ZIP, checksum and manifest; the manifest must point to the ZIP uploaded for the same release. The ZIP is the install asset. Don't rename the ZIP without updating its manifest entry.

## Credits

Coverarr is an independent plugin, not part of Jellyfin or the *arr projects. The idea of using response filters was inspired by [Jellyfin Dynamic Library](https://github.com/pythcon/jellyfin-dynamic-library), which serves virtual items for a different use case.

**This product uses the TMDB API but is not endorsed or certified by TMDB.** See [The Movie Database](https://www.themoviedb.org/) for its service and artwork terms. The MIT license covers this repository's software, not third-party images or metadata.
