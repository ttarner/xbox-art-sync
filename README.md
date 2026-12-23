# XboxArtSync

XboxArtSync is a .NET 8 Windows desktop and command-line tool for replacing low-resolution third-party library artwork cached by the Xbox App with deterministic, portrait-oriented artwork from SteamGridDB. It currently supports Steam and Epic Games, keeps every Xbox filename unchanged, and maintains verified, versioned backups for every replacement.

> Close the Xbox App before applying or restoring artwork. Xbox can lock or regenerate its cache files. XboxArtSync reports locks and never kills processes automatically.

XboxArtSync is not affiliated with Microsoft, Epic Games, Valve, Steam, or SteamGridDB. Artwork remains the property of its respective owners.

## Install and API key

Download the artifact for `win-x64` or `win-arm64` and extract it. Run `XboxArtSync.Gui.exe` for the desktop interface or `XboxArtSync.exe` for the CLI. Obtain an API key from [SteamGridDB](https://www.steamgriddb.com/profile/preferences/api). The GUI accepts the key in its settings panel; it is only written to `config.json` when **Store key in config.json** is selected. For CLI use, you can set it for your Windows account:

```powershell
setx STEAMGRIDDB_API_KEY "your-key"
```

Open a new terminal after `setx`. You can alternatively use `--api-key` or place `apiKey` in `%APPDATA%\XboxArtSync\config.json`. Command-line takes precedence over the environment, which takes precedence over configuration. Secret values are redacted by `config show` and never logged. Windows Credential Manager is not currently used.

The default library root is `%LOCALAPPDATA%\Packages\Microsoft.GamingApp_8wekyb3d8bbwe\LocalState\ThirdPartyLibraries`. Override it with `--cache-directory` or `librariesDirectory` in configuration. Passing the legacy direct `steam` or `epic` subdirectory is also recognized and normalized to its parent.

## Desktop GUI

The GUI shows your library as a wall of covers and follows the Windows light or dark theme. It scans the Xbox app's cache on start; scanning is local and makes no network requests.

1. Filter by **All**, **Steam**, **Epic Games**, or **Added by hand**, or search by title. Tiles marked **Low-res** are below the configured size.
2. Open **Settings** (gear icon) to add your SteamGridDB API key and choose the cover shape (**Square 600×600**, recommended because it works in both **My games** and **Recent**, or **Poster 600×900**), which covers to replace, and whether to allow upscaling.
3. Choose **Find covers**. Tiles with a better cover are marked **New cover**; select one to compare the current and new cover side by side. Untick any game you want to keep as it is.
4. Choose **Apply** and confirm. Every original is verified and backed up before replacement.

Select a replaced game and use **Restore original** to put back its newest verified backup. Long operations show progress and can be cancelled. Shortcuts: **F5** scans again, **Ctrl+F** searches, **Esc** closes the panel or dialog. The GUI and CLI share `%APPDATA%\XboxArtSync\config.json`, metadata caches, backup manifests, and safety checks.

## Supported libraries and artwork sources

| Library | Xbox cache identity | Title resolution | Artwork source |
|---|---|---|---|
| Steam | `steam_<app-id>.png` (legacy `Steam-<app-id>.png` also accepted) | Steam App ID through SteamGridDB | SteamGridDB grids |
| Epic Games | `epic_<namespace>_<catalog-item-id>_<app-name>.png` | Local Epic Launcher `.item` manifests, followed by an exact normalized SteamGridDB title match | SteamGridDB grids |

Epic titles are read locally from `%PROGRAMDATA%\Epic\EpicGamesLauncher\Data\Manifests`; XboxArtSync does not sign in to Epic or scrape its storefront. Set `epicManifestDirectory` if Epic's manifests are stored elsewhere. If an Epic manifest is absent or SteamGridDB has no exact title match, that game is reported as `unresolved-game` and skipped rather than risking incorrect artwork. SteamGridDB’s maintained API supports title search and fetching grids by its internal game ID. [SteamGridDB API wrapper documentation](https://github.com/SteamGridDB/node-steamgriddb).

## Safe first run

```powershell
XboxArtSync.exe scan
XboxArtSync.exe plan --verbose --output plan.json
XboxArtSync.exe sync --dry-run
XboxArtSync.exe apply plan.json --yes
```

`plan` never changes Xbox artwork. `sync --dry-run` neither applies artwork nor writes API cache entries. An interactive `sync` asks for confirmation; redirected input requires `--yes`.

## Commands

```powershell
XboxArtSync.exe scan [--json]
XboxArtSync.exe scan --library epic
XboxArtSync.exe plan [--only 1245620] [--exclude 1091500] [--output plan.json]
XboxArtSync.exe plan --library epic --verbose --output epic-plan.json
XboxArtSync.exe apply plan.json [--yes] [--force]
XboxArtSync.exe sync [--dry-run] [--yes] [--only 1245620] [--exclude 1091500]
XboxArtSync.exe sync --policy low-resolution --language it --yes
XboxArtSync.exe restore --latest
XboxArtSync.exe restore --operation OPERATION_ID
XboxArtSync.exe restore --app-id 1245620
XboxArtSync.exe restore --game-id "epic:<namespace>:<catalog-item-id>:<app-name>"
XboxArtSync.exe restore --all
XboxArtSync.exe status
XboxArtSync.exe config init
XboxArtSync.exe config show
XboxArtSync.exe config path
XboxArtSync.exe config set language it
XboxArtSync.exe config set profile xbox-square
XboxArtSync.exe watch --interval 00:15:00 --yes
```

Global options are `--api-key`, `--cache-directory`, `--library all|steam|epic`, `--language`, `--json`, `--verbose`, `--quiet`, and `--no-color`. The default library selection is `all`. `--only` and `--exclude` accept either a raw game ID or a complete `library:id` identity. Policies are `missing`, `low-resolution` (default), `unmanaged`, and `always`. Use `--force` only after reviewing a stale plan or a user-modified destination.

## Backups, restore, and idempotency

Before replacement, XboxArtSync hashes the original, processes the download into a same-volume temporary PNG, creates and verifies a backup under `%LOCALAPPDATA%\XboxArtSync\backups\<operation-id>`, atomically moves the replacement, verifies its hash, and writes a manifest under `%LOCALAPPDATA%\XboxArtSync\manifests`. A failure before replacement leaves the original untouched; a later failure restores the verified backup.

Restore refuses to overwrite artwork whose hash no longer matches the installed replacement unless `--force` is explicit. The default policy acts only below configured resolution thresholds. Manifest hashes prevent repeatedly replacing the selected image while still detecting Xbox cache regeneration.

## Watch mode

`watch --yes` monitors supported subdirectories under `ThirdPartyLibraries` with `FileSystemWatcher`, a two-second event debounce, a bounded queue, and periodic full reconciliation. Use `--library epic` or `--library steam` to restrict it. Ctrl+C shuts it down. Manifest and hash state persists between runs. Reconciliation handles events Windows may lose and Xbox cache regeneration without repeatedly processing already-managed artwork.

## Configuration

Configuration is stored at `%APPDATA%\XboxArtSync\config.json` with schema version 1:

```json
{
  "schemaVersion": 1,
  "librariesDirectory": null,
  "cacheDirectory": null,
  "epicManifestDirectory": null,
  "preferredLanguage": "en",
  "artworkProfile": "XboxSquare",
  "targetWidth": 600,
  "targetHeight": 600,
  "minimumWidth": 400,
  "minimumHeight": 400,
  "fitMode": "Blur",
  "preferOfficialArtwork": true,
  "selectionPolicy": "LowResolution",
  "maxConcurrency": 4,
  "httpTimeoutSeconds": 30,
  "metadataCacheTtlHours": 168,
  "watchReconciliationMinutes": 15,
  "autoCloseXbox": false,
  "allowUpscale": false,
  "maximumCandidates": 50,
  "maximumDownloadBytes": 26214400,
  "maximumPixelCount": 40000000
}
```

`librariesDirectory` is the preferred multi-library root setting. `cacheDirectory` remains as a compatibility alias for older configurations; when it points directly to `steam` or `epic`, XboxArtSync automatically uses the parent `ThirdPartyLibraries` directory. `artworkProfile` can be `XboxSquare`, `Poster`, or `Custom`; use `config set profile xbox-square` or the GUI selector to apply all dimensions consistently. Existing 600×900 configurations are recognized as `Poster` and preserved until changed explicitly. New reusable plans use schema version 2 and include `{ library, id }` identities. Generate a new plan after upgrading; existing schema-1 Steam backup manifests are migrated when read.

When `preferOfficialArtwork` is `true` (the default), XboxArtSync first uses each game's **official store cover**:

- **Steam:** the library capsule shown in the Steam library. The current asset path is read from Steam's local library cache and the 2x capsule is downloaded from Steam's public CDN; only the App ID is sent.
- **Epic:** the tall box art shown in the Epic library, found in the catalog data the Epic Games Launcher caches locally (`catalog-cache.json` for the new launcher, `catcache.bin` for the legacy one, or under `epicManifestDirectory` when set) and downloaded from Epic's CDN.

SteamGridDB is used when no official cover is available, and for every game when `preferOfficialArtwork` is `false`.

**Games added to the Xbox app by hand** ("Add a game from your PC", shown as *From device*) form the `custom` library. The Xbox app keeps their images in `LocalState\CustomLibraryManagement\Images`, separate from the Steam and Epic caches, so a game added this way (for example an Epic game added manually) uses that image even if the Epic cache has one too. XboxArtSync reads the titles from the Xbox app's list of these games, looks for an official Epic cover with the same title (base games only, never DLC), and otherwise searches SteamGridDB by title. These images are often already large, so the default `LowResolution` policy keeps them; select the `Unmanaged` policy once to replace them.

SteamGridDB candidates must be static, non-NSFW, and meet minimum dimensions. Ranking first prefers candidates within 8% of the selected profile's aspect ratio, then scores resolution, language, community score, and style deterministically. When no matching ratio exists, it falls back to the best candidate and fits it with the configured `fitMode`. `blur` (the square profile's default) keeps the whole image and fills the remaining space with a blurred copy of it, so titles are never cut off and no black bars appear; `crop` and legacy `cover` fill and center-crop; `contain` pads; `none` keeps source dimensions. Tiny images are not upscaled unless `allowUpscale` is enabled.

## Exit codes

| Code | Meaning |
|---:|---|
| 0 | Success |
| 1 | Partial failure/cancellation |
| 2 | Invalid arguments or configuration |
| 3 | Missing or invalid API key |
| 4 | Cache unavailable |
| 5 | Network/API failure |
| 6 | File operation failure |
| 7 | Confirmation required |

With `--json`, stdout contains JSON only and diagnostics go to stderr.

## Build

```powershell
dotnet restore XboxArtSync.sln
dotnet format --verify-no-changes
dotnet build XboxArtSync.sln -c Release
dotnet test XboxArtSync.sln -c Release
./build.ps1
```

Framework-dependent run:

```powershell
dotnet run --project src/XboxArtSync.Cli -- scan
dotnet run --project src/XboxArtSync.Gui
```

### Visual Studio Code

Open the repository folder in VS Code and install the recommended C# Dev Kit extensions when prompted. Copy `.vscode/.env.example` to `.vscode/.env` and set your SteamGridDB API key; the real `.env` file is ignored by Git.

- Press `Ctrl+Shift+B` for the default Release build.
- Use **Terminal → Run Task** for restore, formatting verification, unit tests, integration tests, the complete verification sequence, or Windows publishing.
- Open **Run and Debug** and choose `XboxArtSync GUI`, `XboxArtSync: scan`, `XboxArtSync: sync dry-run`, or `XboxArtSync: custom command` before pressing `F5`.
- Tests are also discoverable and debuggable through VS Code's Testing view.

`build.ps1` publishes framework-dependent, Windows x64, and Windows ARM64 single-file outputs under `artifacts/`. CLI builds use `framework-dependent`, `win-x64`, and `win-arm64`; GUI builds use `framework-dependent-gui`, `win-x64-gui`, and `win-arm64-gui`. Trimming is intentionally disabled because reflective JSON, WPF, and CLI behavior are not assumed trim-safe without a dedicated trim audit.

## Troubleshooting

XboxArtSync writes normal results to stdout and diagnostics to stderr. After a command, PowerShell's `$LASTEXITCODE` contains the [exit code](#exit-codes):

```powershell
.\XboxArtSync.exe scan
$LASTEXITCODE
```

### Cache and file errors

| Reported message or symptom | Cause and fix |
|---|---|
| `Xbox third-party libraries directory was not found` | Install or update the Xbox App and start it once. Otherwise locate `ThirdPartyLibraries` and pass it explicitly: `.\XboxArtSync.exe scan --cache-directory "D:\path\to\ThirdPartyLibraries"`. Use `config set librariesDirectory "D:\path\to\ThirdPartyLibraries"` to save the override. |
| `No compatible third-party library artwork files found` | The selected supported library folders contain no recognized files. Steam normally uses `steam_<numeric-app-id>.png`; Epic uses `epic_<namespace>_<catalog-item-id>_<app-name>.png`. Run `scan --library steam` or `scan --library epic` to isolate the problem. |
| `Cannot read cached artwork (it may be locked)` or an access-denied error | Fully exit the Xbox App, including its notification-area window, and retry. If necessary, confirm in Task Manager that the Xbox App itself has stopped. XboxArtSync deliberately does not kill processes. Administrator privileges should not be required. |
| `Source no longer exists` | Xbox regenerated or deleted the file after the plan was created. Discard the old plan, run `plan --output plan.json` again, and apply the new plan. |
| `Source hash changed since planning` or status `stale` | The artwork changed after planning. Regenerate the plan. Use `--force` only after confirming the current file is safe to replace; it disables the stale-source safeguard. |
| `Plan source is outside the selected library cache or has an invalid filename` | The plan was created for a different library root, was manually edited, or is untrusted. Select the same `ThirdPartyLibraries` root with `--cache-directory` or generate a fresh plan. Do not use `--force`; it does not and should not bypass path validation. |
| `Backup verification failed` or `Replacement verification failed` | A disk, antivirus, synchronization, or file-locking problem interrupted verification. The tool attempts to retain/restore the original. Close Xbox, check free disk space and filesystem health, then retry with a new plan. Do not delete the backup directory. |

### SteamGridDB and network errors

| Reported message | Cause and fix |
|---|---|
| `SteamGridDB API key is missing` | Set the key for the current PowerShell session with `$env:STEAMGRIDDB_API_KEY = "your-key"`, pass `--api-key`, or add `apiKey` to the configuration file shown by `config path`. For VS Code debugging, copy `.vscode/.env.example` to `.vscode/.env` and set the key there. |
| `SteamGridDB rejected the API key` or HTTP `401`/`403` | Generate or copy a valid key from SteamGridDB. Remove accidental spaces or quotes stored as part of the value. If you used `setx`, restart the terminal and VS Code because existing processes do not receive the new environment variable. `config show` displays `***` instead of the secret. |
| `SteamGridDB could not be reached` | Check internet access, DNS, VPN, proxy, firewall, and system time. Confirm that `https://www.steamgriddb.com` is reachable in a browser, then retry. |
| `SteamGridDB remained unavailable after retries` or HTTP `429`/`5xx` | The service is rate-limiting requests or temporarily unavailable. XboxArtSync already retries transient responses and honors `Retry-After`; wait a few minutes before trying again. Reducing `maxConcurrency` in `config.json` can help with repeated rate limits. |
| `SteamGridDB request failed with HTTP 4xx` | The request is permanently rejected and is not retried. Verify the App ID and API access. Run `scan --verbose` to identify the affected game. |

Never paste a real API key into an issue, screenshot, plan, or diagnostic transcript. Revoke and replace a key if it is exposed.

### Artwork selection and image errors

| Reported message or symptom | Cause and fix |
|---|---|
| `No suitable portrait artwork found` or plan issue `no-suitable-artwork` | All returned candidates were animated, NSFW, below the required resolution, excluded by style, or otherwise unsuitable. The game is skipped, other games continue planning, and the command returns exit code `1` instead of crashing. With `allowUpscale: false`, candidates must meet both the minimum and target dimensions. Review the selected profile, target/minimum dimensions, and `excludedStyles`, then rerun `plan --verbose`. High-resolution targets may exclude otherwise useful candidates. |
| Artwork looks correct in **My games** but narrow in **Recent** | The Xbox App crops artwork in **My games** but displays the full file in the nearly square **Recent** tile. Select the default `xboxSquare` profile (`600×600`), rebuild the plan, and apply it. XboxArtSync detects that the processing format changed and replans already-managed files; official Steam artwork is preferred, then a square SteamGridDB candidate, and portrait artwork is fitted with a blurred backdrop instead of being cropped. |
| Plan issue `unresolved-game` for Epic | XboxArtSync could not obtain the Epic title from a local `.item` manifest or SteamGridDB returned no exact normalized title match. Confirm `%PROGRAMDATA%\Epic\EpicGamesLauncher\Data\Manifests` exists, or set `epicManifestDirectory`. Launch/repair the game in Epic to recreate its manifest. The entry is skipped to prevent incorrect artwork. |
| `Artwork is smaller than the target and upscaling is disabled` | The selected image meets the minimum threshold but is smaller than `targetWidth`/`targetHeight`. Prefer lowering the target dimensions or choosing stricter minimums. If intentional, set `allowUpscale` to `true` in `config.json`. |
| `Artwork download exceeds the configured size limit` | The server response exceeds `maximumDownloadBytes`. Prefer another candidate. Increase the limit in `config.json` only when the source is trusted and keep it below the enforced 100 MiB safety maximum. |
| `Decoded artwork exceeds the pixel limit` | The decoded dimensions exceed `maximumPixelCount`, which protects against image bombs. Prefer another candidate. Raising the limit increases memory use and should be done cautiously. |
| `Artwork response is not an image`, `Processed PNG validation failed`, or `Processed output is not PNG` | The CDN returned invalid, expired, or unexpected content. Regenerate the plan to select a current URL, clear `%LOCALAPPDATA%\XboxArtSync\cache` only if the problem persists, and retry later. The original artwork remains protected. |
| No replacements are planned | Under the default `low-resolution` policy, covers that meet the configured thresholds are intentionally skipped. Inspect them with `scan`; use `--policy unmanaged` or `--policy always` only when broader replacement is intended. |

### Restore, configuration, and unattended-mode errors

| Reported message | Cause and fix |
|---|---|
| `Select a backup with --latest, --operation, --app-id, or --all` | Supply one selector, for example `.\XboxArtSync.exe restore --latest` or `.\XboxArtSync.exe restore --app-id 1245620`. Use `status` to check whether backups are available. |
| `Destination was modified after synchronization` or status `refused` | Xbox or a user changed the destination after XboxArtSync installed the replacement. Preserve a copy and inspect it first. Only then use `restore ... --force` if overwriting that modification is intentional. |
| `Backup is missing`, `Backup hash is invalid`, or `Manifest contains an unsafe path` | The backup/manifest was deleted, corrupted, moved, or edited. `--force` cannot bypass backup integrity or path checks. Restore the `%LOCALAPPDATA%\XboxArtSync\backups` and `manifests` directories from an external backup if available. |
| `Confirmation required; pass --yes` or exit code `7` | Input is redirected or the command is unattended. Review a dry run first, then rerun the mutating command with `--yes`. `watch` always requires `--yes`. |
| `Invalid interval` | Use minutes such as `--interval 15m` or a `hh:mm:ss` value such as `--interval 00:15:00`. |
| `Unknown selection policy` | Use exactly `missing`, `low-resolution`, `unmanaged`, or `always`. |
| `Configuration file is empty`, `Configuration contains invalid JSON`, `Unsupported configuration schema`, or a configuration range error | Fix the file shown in the message, which includes the line and byte position, or rename the invalid file and run `config init` to create safe defaults. User configuration accepts `//`/`/* */` comments and trailing commas. Other malformed JSON produces a concise message and exit code `2`, never a stack trace. Preserve the old file until any useful non-secret settings have been copied. |
| `JSON file is empty or invalid` or `Unsupported plan schema` | The plan is truncated, malformed, or from an incompatible version. Do not repair unknown plan data by hand; generate a new plan with the installed XboxArtSync version. |

### Privacy

There is no telemetry, registry modification, or administrator requirement. Network calls go to SteamGridDB and the selected HTTPS image CDN. Resolving Epic entries sends the locally discovered game title—not Epic credentials, install paths, namespace, catalog ID, or app name—to SteamGridDB's autocomplete endpoint. Use `scan --library epic` for local-only discovery; `plan` and `sync` require this title lookup. Local response caches expire after the configured TTL. Paths and API keys are not emitted to normal logs, although explicit status/config-path output necessarily shows a local path.

## Reference and license

Behavior was independently reimplemented with the MIT-licensed [Xbox PC Library Art](https://github.com/tetraguy/Xbox-PC-Library-Art) project as a behavioral reference. No WPF code is wrapped or copied. XboxArtSync itself is MIT licensed; see `LICENSE`.
