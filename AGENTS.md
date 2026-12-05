# Cinema Guard

Rules for every agent working in this repository. Read this first, then the area files it points to.

## What it is and where it runs live

Cinema Guard mutes swearing in video and audio files. It has three parts:

- **Windows app**: WinUI 3, .NET 10, x64, unpackaged. The app is `Cinema Guard/`, all logic (no UI) is
  `src/CinemaGuard.Core/`, the setup program is `installer/CinemaGuard.Installer/`.
- **Browser extension** (Manifest V3, Chrome, Brave, Edge): `extension/`. It mutes swearing on YouTube and other
  sites from their captions, with the same word lists as the app. On the Chrome Web Store, id
  `maidlcfjpdcmfbbkdbijfhegbbnoicfn`:
  https://chromewebstore.google.com/detail/cinema-guard/maidlcfjpdcmfbbkdbijfhegbbnoicfn
- **Userscript**: `userscript/cinema-guard-youtube.user.js`. The Tampermonkey script the extension grew out of,
  YouTube only, superseded by the extension. Leave it alone unless asked.

Live:

- App download and update feed (Velopack): https://wavebit.dev/software/cinemaguard
  (`CinemaGuard-Setup.exe` is in that folder). The feed is served by the wavebit.dev site.
- Source and issues: https://github.com/nieuwoudtza/Cinema-Guard
- Licence: MIT No Attribution. The WaveBit name and logo are not part of it.

## Everyday commands

Run from the repository root, in PowerShell.

```powershell
# Desktop app
dotnet build "Cinema Guard.slnx" -c Debug
dotnet test "tests\CinemaGuard.Core.Tests\CinemaGuard.Core.Tests.csproj"
& ".\Cinema Guard\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\Cinema Guard.exe"

# Extension tests (Node)
node --test tests/extension/changelog.test.mjs tests/extension/core.test.mjs

# Publish the desktop app: builds a release into deploy\desktop\feed\
.\publish.ps1                          # no arguments: today's date and the next free iteration
.\publish.ps1 -SkipPreviousDownload    # the very first release only

# Pack the extension for the Chrome Web Store
.\publish-extension.ps1                # writes deploy\chrome-web-store\cinema-guard-<version>.zip
```

- The extension has no build step. To try it, load the `extension` folder unpacked at `brave://extensions`
  (Developer mode, Load unpacked), then reload it after a change.
- Every debug build of the app raises the counter in `build-number.json`, which is git-ignored.
- `publish.ps1` uploads nothing. The owner puts the contents of `deploy\desktop\feed\` on the server, and uploads
  the extension zip in the Chrome Web Store dashboard (every field it asks for is in
  `deploy/chrome-web-store/listing.md`). Releasing is the owner's decision: do not run either script unless asked.
- What the scripts write under `deploy/` is git-ignored. The rest of `deploy/` is kept.

## Rules for every change

- **Keep the build and the tests green.** Build the solution and run the .NET tests for any change to the app or
  `src/`. Run the Node tests for any change to `extension/shared/` or the extension's changelog. Match the style
  of the code around the change.
- **Write each change in the right changelog, as you make it, one `- ` line per change, in plain words for the
  user:**
  - Desktop app changes: under `## Unreleased` in `CHANGELOG.md`. `publish.ps1` renames that heading to the
    version and date, so commit `CHANGELOG.md` with the release.
  - Extension changes: under `## Unreleased` in `extension/CHANGELOG.md`. `publish-extension.ps1` raises the
    last part of the version in `extension/manifest.json` and renames that heading to the new version. Never
    raise the manifest version or name a version heading by hand.
  - Both files are shown to users (the app's Settings, About, What's new; the extension's options page). Keep
    the `## <version> — <date>` heading format; `tests/extension/changelog.test.mjs` checks the extension's.
- **The extension's popup and options page must work at phone width (360 px) and on touch screens, as well as on
  desktop.** Controls are touch-sized on touch screens and nothing scrolls sideways at 360 px. Check both after
  any change to `extension/popup/`, `extension/options/` or `extension/ui/`.
- **The app and the extension share their behaviour.** `extension/shared/` is a port of the app's core: word
  catalogue, matching, caption parsing and mute timing. The extension's options import the app's
  `settings.json`. A change to how words are matched or muted in one is checked against the other, and a
  difference that is on purpose goes in the changelog. (`docs/parity.md` is a record of an old test run, not a
  rule.)
- **The user's original file is never changed.** The app writes a new file; the rules in the README's
  "Good to know" hold for every change.
- Plain, short sentences in user-facing text. Keep the README in step with what the app does when behaviour
  changes.
- Developer docs for the app (queue, speech models, command line, how a file is processed, updates) are in the
  "For developers" part of `README.md`. Change that part together with the code it describes.

## Read before you work on an area

There are no files in `docs/agents/` yet. When an area gets rules of its own, they go in
`docs/agents/<area>.md` and a line for the file is added here saying when to read it.

## Other md files

| File | What it is | Agents |
|---|---|---|
| `README.md` | What the app is and does, how to use it, and (under "For developers") how it is built, run, released and tested | Read before app work; update it when behaviour it describes changes |
| `CHANGELOG.md` | What changed in each desktop release; embedded in the app | Write under `## Unreleased`; leave released sections alone |
| `extension/README.md` | What the extension does, how to load it unpacked, its folder layout | Read before extension work; update it when the layout or sites change |
| `extension/CHANGELOG.md` | What changed in each extension version; read by the options page | Write under `## Unreleased`; leave released sections alone |
| `docs/parity.md` | Record of a side-by-side test run of the old WinForms app and this one | Leave alone |
| `deploy/chrome-web-store/listing.md` | Every field of the Chrome Web Store listing, privacy answers included | Read before listing or permission changes; update it when the extension's permissions or features change |
| `todo.md` | An old backlog note (Linux version). The todos live in OpenChamber | Leave alone |

## Where a new rule goes

- A rule for one area: `docs/agents/<area>.md`, with a line in "Read before you work on an area" above.
- A rule for every change in this project: this file, in a line or two.
- A rule for every project: the global `AGENTS.md` (`C:\Users\Ian\.config\opencode\AGENTS.md`).
- Do not write what is done or left to do in any md file: git and the todos say that.
