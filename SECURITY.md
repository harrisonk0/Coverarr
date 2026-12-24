# Security and privacy

Use a supported Jellyfin version and ordinary Jellyfin account and network access controls. This plugin is disabled by default; opt in only for known library folders. Do not post keys, logs containing authentication headers, private item IDs or artwork URLs containing temporary tags in public issues. To disable it, uncheck Enable in the Coverarr settings, or uninstall it and restart Jellyfin.

The plugin reads Jellyfin's 12.4 SQLite catalogue in read-only mode. It supplements responses after native item resolution; it does not implement a playback, login or permissions endpoint. A tagged artwork URL works as a limited, temporary capability for one item and image type. Do not treat a tag as a substitute for keeping your server private. Image requests never follow redirects. Only validated JPEG/PNG bytes are accepted. A provider authorization or rate-limit error stops new outbound requests for that lane until restart.
