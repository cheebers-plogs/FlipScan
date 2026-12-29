# Flip Scan — in-game Universalis flip checker (Dalamud plugin)

Checks the same flips as the `ffxiv_flip_scan.py` scanner, but inside FFXIV
through XIVLauncher/Dalamud: items that are cheap on Chaos/Light worlds and
profitable to list on Cerberus (or any world you configure).

## What it does

- `/pflip` opens the results window; `/pflip scan` runs a scan directly.
- Two-pass scan, same math as the python scanner:
  1. **Screen** every marketable item (~16.8k) with aggregate Universalis
     calls; keep items where the sell world's price beats a source world's
     and there is real demand.
  2. **Refine** the top candidates with full listings + sale history and
     compute: buy price (cheapest real listing, sell world excluded),
     list price = min(lowest ask, median of recent sales) x 0.97,
     net after tax, units available, sales/day, expected profit, risk.
- Table shows Item, Buy, List at, Units, Net/unit, Moves, Expected, Risk,
  Notes. Double-click a row to copy the flip summary to the clipboard.
- `/pflip detail <item>` prints a deep dive (asks, velocity, cheapest offers)
  to chat. `/pflip refresh` re-downloads the item pool. `/pflip tax 5` sets
  the tax rate.
- Rate limits respected: max 8 concurrent connections, ~22 req/s, 3 retries.
- Item pool is cached in the plugin config folder (auto-refreshes after
  7 days; refresh once per patch with `/pflip refresh`).
- Item names come from a third-party marketable-item list; ids it doesn't
  know about are resolved in the background from each item's Universalis
  page title and cached in `name_overrides.json`, so they only fetch once.

## Build

Requires the .NET 10 SDK. From this folder:

```bash
dotnet build -c Release
```

`Dalamud.NET.Sdk` (pinned to Dalamud API 15) is restored automatically from
nuget.org; no game installation needed to compile. The release output lands
in `bin/Release/` with `FlipScan.dll`, and DalamudPackager also builds a
ready-to-install package in `bin/Release/FlipScan/` (`FlipScan.json`
manifest + `latest.zip`).

## Install (personal use)

1. Build as above.
2. Copy the contents of `bin/Release/FlipScan/` (`FlipScan.dll`,
   `FlipScan.json`, and optionally `latest.zip`) into your Dalamud
   dev-plugins folder:
   - Windows: `%AppData%\XIVLauncher\devPlugins\FlipScan\`
3. In-game, run `/xlplugins`, find **Flip Scan** under dev plugins and
   install/load it.
4. Type `/pflip` in chat.

Notes:

- Personal use only. Dalamud's AI policy does not accept entirely
  AI-generated plugins into the official repository, so do not publish this.
- Universalis data can be up to 30 minutes old; confirm prices in-game
  before spending gil.
- The market board tax depends on your retainer's city; set it with
  `/pflip tax <percent>` (default 5%).