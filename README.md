<p align="center">
  <img src=".github/readme/banner.gif" alt="DandyPicker: One Claude per plant" width="100%">
</p>

<p align="center">
  <img alt="made with: C#" src="https://img.shields.io/badge/made%20with-C%23-ffe08a?style=flat-square&logo=dotnet&logoColor=white">
  <img alt="version: 2.1.1" src="https://img.shields.io/badge/version-2.1.1-f2c14e?style=flat-square">
  <img alt="platform: Windows and Linux" src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-2a3150?style=flat-square">
  <img alt=".NET: 10" src="https://img.shields.io/badge/.NET-10-512bd4?style=flat-square">
</p>

<p align="center">
  <a href="#what-it-does">What it does</a> ·
  <a href="#see-it-in-action">See it in action</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#building">Building</a> ·
  <a href="#history">History</a>
</p>

<table>
<tr>
<td width="52%"><img src=".github/readme/hero.gif" alt="DandyPicker in action" width="100%"></td>
<td>

### One Claude per plant

Run Claude Desktop with more than one account at the same time, e.g. work and personal side by side. Named for the Claude logo looking like a dandelion.

</td>
</tr>
</table>

> [!NOTE]
> Plan usage is off by default. Turning it on reads each profile's sign-in and sends it to Anthropic only (api.anthropic.com or claude.ai); see [Plan usage](#plan-usage-off-by-default).

## What it does

- **Several accounts at once.** Each profile is its own Claude Desktop with its own data folder, so work and personal run side by side, each signed in.
- **Each profile is a plant.** It grows from the profile's name and folder: the seeds spell them out, and no two plants grow alike.
- **Plan usage at a glance, if you want it.** Opt in to see each profile's session and weekly usage as rings round its flower.
- **Sessions across accounts.** Read any Claude Code chat from any profile, put it in another profile's sidebar, keep the copies in sync on their own, or link a project folder so its chats sync between profiles when you click.
- **A way back.** Unarchive a chat, or restore one deleted in Claude for up to 30 days.
- **Links to the right profile.** Turn on **Claude links** and DandyPicker opens `claude://` links itself, sign-in included, and asks which profile gets each one.

## How it works

Claude Desktop is an Electron app. Starting it with
`--user-data-dir="<folder>"` gives that instance its own data folder, which
means its own sign-in, chats and settings, and its own single-instance lock, so
it runs alongside the normal one. DandyPicker keeps a list of these profiles
and launches each with the right folder.

Each profile is a plant: a dandelion on a stem, growing from a patch of soil
with circuit-board roots. When the window opens they grow in one after another.

- **✕** next to a running profile closes its Claude, after asking (so does
  **Close Claude** in its ⋯ menu).
- **Open**: start a profile. A running one shows **Show window** instead,
  which brings it to the front. While it runs, its frame glows, and white dots
  run down its roots and leave as little packets of its own bits. When it
  closes, its seeds wilt toward the ground and its leaves fold up.
- **Click the plant** to customize it: name, color, waviness, stem bend and
  seed tips. Hovering makes it sway.
- **The bell** counts what needs you: an update, chats out of sync, a sign-in
  link on the clipboard. Click it to show or hide them over the plants.
- **⋯ menu**: **Customize**, **Send sign-in link** (see below), **Open data
  folder**, **Desktop shortcut** and **Remove from list**. Removing never
  deletes the profile's data folder.
- **Open data folder** goes to the folder Claude really uses. Claude is a
  packaged (MSIX) app, so Windows may keep the files in the package's private
  copy of AppData rather than the path shown.

The plant is grown from the profile's name and folder. Starting just clockwise
of the stem, each seed is one of four lengths (2 bits), so four seeds spell one
byte of `name/folder`: the picture can be read back like a QR code (**Show the
code** in the Customize window). The same text also hashes to three seed
words, like `mallow · hazel · marrow`, which name the flower, pick its default
color, and seed its soil, pebbles and roots, so no two profiles grow alike.
Each plant has one leaf per place in the list: profile 1 has one leaf. The look
you choose never changes what the seeds say.

Profiles are stored in `profiles.json` next to the .exe (on Linux, in
`~/.config/DandyPicker`). An empty `dataDir`
means Claude's default folder; `color`, `wave`, `bend` and `tips` (the
flower's look) are optional.

## Plan usage (off by default)

**Usage off/on** in the corner can show each profile's 5-hour session and
weekly usage as two rings round its flower (gold for the session, blue for the
week, coral when nearly out), with the reset times under its name.

There's no public API for this, so it's off unless you turn it on, and turning
it on first explains what it does. When on, DandyPicker reads the sign-in token
Claude Desktop keeps in each profile's `config.json` (decrypting it with your
Windows account's key, as Claude does) and sends it to api.anthropic.com,
every few minutes, to the usage address Claude Code's `/usage` uses. It never
renews the token, so it can't sign a profile out. Claude keeps the token fresh
while the profile is open; once it has expired, DandyPicker falls back to the
profile's claude.ai sign-in cookie, which Claude only unlocks while the
profile is closed. Tokens and cookies are kept in memory just for that request.
These are unofficial addresses, so it may stop working at any time. When new
numbers can't be read, the last ones stay up, marked "as of" their time; with
none to show, the profile says "Usage unavailable" with the reason.

To see the rings with made-up numbers, without reading any sign-in, start
`DandyPicker.exe --demo-usage`. The setting is saved in `settings.json`.

## Sessions

The **Sessions** tab (or **Its sessions...** in a profile's ⋯ menu) lists
every Claude Code chat on this PC, from every profile: where it came from, a
summary, what it changed, and the whole conversation. Picking a profile narrows
the project list to that profile's projects. **Refresh** (or F5) checks again
which profiles and chats are open and re-reads the chats; clicking an open
profile's pill closes it.

Every profile reads chats from the same `~\.claude\projects` folder; only the
small record that puts a chat in a sidebar belongs to one account. So
**Share to** writes that record into another profile, and the same chat then
shows in both sidebars, where either account can read it and carry on.
**Linked folders** do that for a whole project: link a folder to two or more
profiles, and **Sync** puts every chat from it in all of their sidebars, brings
copies up to the most recently used one, keeps the nesting, and fills in
same-named groups. Linked folders only sync when you click.

**Out of sync** lists every chat in two or more sidebars whose copies have
drifted apart, and which profile is behind; the bell on the Profiles tab says so
when there are any. Tick **Keep in sync automatically** on a chat and DandyPicker
brings the copies behind up to date by itself, once a minute and whenever a
profile closes, as soon as the profiles behind are closed. Open profiles are
never written to.

**Unarchive in** (on a chat's Sidebars card) puts an archived chat back in a
profile's sidebar. **Recently deleted** brings back chats deleted in Claude.
Claude can't be stopped from deleting one, so while DandyPicker runs it keeps a
copy of every sidebar record and a hard link to every transcript (a second name
for the same file: no extra space while the original is there) in
`~\.claude\session-share\keep`. When a chat's record goes and Claude's
`deleted_` marker appears, it's listed for 30 days (or 7 to 90, or off), with
**Restore**, **Read** and **Delete now**; **Read** opens the chat's page, which
has **Restore** too. Restoring puts the record and transcript back and removes
Claude's delete markers (backed up first). A chat made and deleted while
DandyPicker wasn't running can't be kept, and a deleted chat's transcript keeps
using disk space until it's let go.

- It only writes to a profile that's closed (Claude reads its list when it
  starts and could overwrite the change), and backs up every record or
  settings file it changes to `~\.claude\session-share\backups` first.
- Permission modes, folder trust and connectors aren't copied; each account
  keeps its own. It never removes a chat's original record.
- Use a chat in one account at a time: two accounts writing to the same chat at
  once can corrupt it.

For a fresh start instead, **Make handoff** writes a note (what you asked,
files changed, where it ended) to `~\.claude\handoffs` with a prompt to paste
into a new session; **+ AI summary** adds a written summary from `claude -p`.

## Signing a new profile in

Google sign-in finishes in your browser, which hands the result back with a
`claude://` link. Windows normally sends those links to the default Claude
window, never to the profile that asked. DandyPicker can open them instead:

1. At the bottom of the Profiles tab, click **Claude links: off ▾** and choose
   **Ask which profile**.
2. In the Windows settings page that opens, choose DandyPicker for `CLAUDE`.
   Windows only lets you make that choice yourself. Until you do, DandyPicker
   shows **one step left**. On Linux there's no such page: it's on right away.
3. Open the new profile and start signing in from its window. When the browser
   comes back, DandyPicker asks which profile gets the link: pick that one.

This covers every `claude://` link, such as a page's **Open in Claude** button,
even when the page never shows the link. DandyPicker starts if it's closed.
Any website can open such a link, so nothing is passed on until you pick a
profile, and links with characters that could add options to Claude's command
line are ignored.

It registers for your Windows account only (no admin rights) and updates the
path at each start. Turn it **Off** in the same menu before deleting
`DandyPicker.exe`, or Claude links may stop opening.

On Linux it registers with `xdg-mime` (from `xdg-utils`), and takes the links
back while it's open if Claude makes itself the default again. Turning it off
gives them back to the app that had them.

Without it, if the page lets you copy its link: cancel the browser's "Open
Claude?" prompt, copy the link and switch back to DandyPicker, which shows a
**Send to <profile>** button for each running profile. You can also paste the
link from the profile's ⋯ menu.

## See it in action

Every clip is the real project, recorded with Readmotion. Nothing is mocked up.

<table>
<tr>
<td align="center"><img src=".github/readme/clip_grow.gif" width="400" alt="Grow: the profiles grow in, one after another"><br><b>Grow</b>: the profiles grow in, one after another</td>
<td align="center"><img src=".github/readme/clip_sway.gif" width="400" alt="Sway: hover a plant and it sways"><br><b>Sway</b>: hover a plant and it sways</td>
</tr>
<tr>
<td align="center"><img src=".github/readme/clip_customize.gif" width="400" alt="Customize: color, waviness, stem bend and seed tips"><br><b>Customize</b>: color, waviness, stem bend and seed tips</td>
<td align="center"><img src=".github/readme/clip_code.gif" width="400" alt="Code: the seeds spell the profile's name and folder"><br><b>Code</b>: the seeds spell the profile's name and folder</td>
</tr>
</table>

## Getting started

1. Build it with `build.cmd` (see [Building](#building)) and run `DandyPicker.exe`.
2. Click **Plant a profile** for each account, then **Open** it.
3. Sign in from that profile's window; see [Signing a new profile in](#signing-a-new-profile-in) for Google sign-in.

### On Linux

Claude Desktop itself supports Ubuntu 22.04 or later and Debian 12 or later
([how to install it](https://code.claude.com/docs/en/desktop-linux)).
DandyPicker comes as:

- **Ubuntu, Debian and relatives**: `DandyPicker-linux-x64.deb` (or `arm64`).
  Install it with `sudo apt install ./DandyPicker-linux-x64.deb`.
- **Any other distro**: `DandyPicker-linux-x64.tar.gz`. Unpack it and run
  `./install.sh`, which needs no root (`./install.sh --uninstall` removes it).
  If the system lacks a library it needs, the installer says which and how to
  get it.
  Fedora, Arch and others need an unofficial Claude Desktop package. If yours
  isn't on the PATH as `claude-desktop`, set `DANDYPICKER_CLAUDE` to its path.

What's different from Windows:

- **Desktop shortcut** is **Add to app menu**.
- Window titles like "Claude (Work)" only work in X11 sessions: Wayland doesn't
  let one app rename another's windows.
- Plan usage reads Claude's key from GNOME Keyring. KDE Wallet isn't supported
  yet.
- DandyPicker doesn't update itself; install the newer package over the old one.

## Building

DandyPicker is C# with [Avalonia](https://avaloniaui.net/). `build.cmd`
publishes a single self-contained `DandyPicker.exe` into the repo folder. It
needs the .NET 10 SDK. Close DandyPicker first. The plants are drawn and
animated by `src\PlantView.cs` from the layout in `src\Plant.cs`.

The text is [Atkinson Hyperlegible](https://www.brailleinstitute.org/freefont/)
Next and Mono, bundled from `assets\fonts` under the SIL Open Font License
(`assets\fonts\OFL.txt`).

`dandelion.ico` is drawn by `tools\make-dandelion-icon.ps1`:

```powershell
.\tools\make-dandelion-icon.ps1 -OutIco dandelion.ico -OutPreview dandelion.png
```

`claude.ico` (used for per-profile desktop shortcuts) is extracted from the
installed Claude app and isn't tracked:

```powershell
Add-Type -AssemblyName System.Drawing
$exe = Join-Path (Get-AppxPackage Claude).InstallLocation 'app\Claude.exe'
$fs = [IO.File]::Create("$PWD\claude.ico"); [Drawing.Icon]::ExtractAssociatedIcon($exe).Save($fs); $fs.Close()
```

On Linux, `./build.sh` builds `DandyPicker` into the repo folder, and
`./build.sh --package` also makes the .deb and .tar.gz in `dist/`. What differs
between the two systems is in `src/Platform.Windows.cs` and
`src/Platform.Linux.cs`; only one of them is built.

## Updating

**Updates: ... ▾** at the bottom of the Profiles tab picks how DandyPicker keeps
itself up to date, shows which version and commit it is, and has **Check now**.
It checks when it starts and every six hours, and changes nothing until you say
so: the bell offers the update, **Update...** shows what's new and asks first,
and **Not now** hides it until there's something newer.

- **New releases** (the default for a downloaded .exe): asks GitHub for this
  repo's newest release and offers it when its version is higher than this
  .exe's. Updating downloads the release's `DandyPicker.exe` and checks it
  against the SHA-256 GitHub lists for it.
- **New commits** (the default for an .exe built in a git checkout with
  `build.cmd`): fetches, and offers an update when the branch has new commits
  upstream, or a rebuild when the checkout is newer than the .exe (the commit
  it was built from is stamped into it). Updating pulls (fast-forward only, so
  it never merges for you) and builds as `build.cmd` does. Uncommitted changes
  are left alone and built in.
- **Off.**

Either way the new .exe takes the old one's place (the running one moves aside
to `DandyPicker.old.exe`, deleted on the next start) and DandyPicker offers to
restart. Output goes to `dandypicker-update.log`.

To make a release, raise `<Version>` in `src/DandyPicker.csproj`, commit, and
push a matching tag (`v2.1.0`); the Build workflow publishes it with the .exe.

## Development

```
assets/   fonts: Atkinson Hyperlegible (SIL OFL)
src/      the app: Avalonia on .NET 10; the plants are PlantView.cs and Plant.cs
tools/    the icon maker, and readmotion/: the config, demo profiles and driver that record this README's media
```

### Recording the README media

The GIFs above are made with Readmotion from `tools/readmotion/readmotion.json`. It runs a copy of the app from `tools/readmotion/.work/demo/` with the made-up profiles in `demo_profiles.json` and usage off, so no real profile or sign-in is touched, and `driver.py` moves the mouse. Close DandyPicker (it runs one copy at a time) and build the demo copy first, since building is slower than the recording waits:

```
python tools/readmotion/demo.py --build
```

Then open the config in the Readmotion app and click **Record all**, then **Create README**, or from a terminal. Keep the screen unlocked and the window uncovered while it records:

```
readmotion-cli capture tools/readmotion/readmotion.json
readmotion-cli build tools/readmotion/readmotion.json
```

## License

Fonts: AtkinsonHyperlegibleMono, AtkinsonHyperlegibleNext (each under its own license, in the repo).

## History

The commits before "Set up git" were reconstructed from the chat the tool was
built in, dated to when each version was made. Each milestone is tagged:

| Tag | Version |
|---|---|
| `v0.1-powershell` | PowerShell + WinForms switcher |
| `v0.2-sign-in-link` | Send sign-in link |
| `v0.3-dandelion-icon` | Dandelion icon |
| `v1.0-exe` | Compiled C# app |
| `v1.1-dandypicker` | Renamed to DandyPicker |

To get any version as its own folder:

```powershell
git worktree add ..\DandyPicker-v0.1 v0.1-powershell
```
