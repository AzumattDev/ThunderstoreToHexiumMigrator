# Thunderstore -> Hexium Migrator

Mirrors my mods from Thunderstore over to Hexium (hexium.gg), which is a Thunderstore-API-compatible
mod repository. It scans every community (game) I have mods in on Thunderstore, checks what's
already on Hexium, and uploads whatever versions are missing. Anything Hexium already has gets
skipped, even if Hexium happens to have a newer version than Thunderstore does.

By default it only migrates the latest version of each mod, since that's the fast and safe option
for most people. Pass `--all-versions` if you want the full version history mirrored too, but read
the [Rate limits](#rate-limits) section first if you're doing that on a big catalog.

Two ways to use it:
- **Desktop app** (`Migrator.UI`): a Windows GUI for picking communities, pasting in your token, and
  running a migration without touching JSON or the command line. See [Desktop app](#desktop-app).
- **Command line** (`Migrator`): scriptable, same engine underneath. See Setup/Usage below.

Both share the `Migrator.Core` library and the same `appsettings.json` format, so a config saved
from one works fine in the other.

## Setup

1. `cp appsettings_example.json appsettings.json`
2. Edit `appsettings.json`:
   - `Namespace` - your Thunderstore/Hexium author or team name.
   - `HexiumAuthorization` - the token from your Hexium account's API token page (Settings -> API
     Tokens on hexium.gg). Paste it as-is; if you paste the raw key without a scheme prefix it adds
     `Bearer ` for you automatically. Leave it empty for dry runs, you only need it once you pass
     `--execute`.
3. `dotnet build Migrator.csproj` (or `dotnet build ThunderstoreToHexiumMigrator.sln` to build the
   CLI, the desktop app, and the shared library all at once)

## Usage

```
dotnet run --project Migrator.csproj                                  # dry run: latest version of each mod, prints + writes migration-plan.csv, no network writes
dotnet run --project Migrator.csproj -- --execute                     # actually migrate latest versions
dotnet run --project Migrator.csproj -- --all-versions --execute      # migrate full version history instead of just latest
dotnet run --project Migrator.csproj -- --only SomeMod,OtherMod       # limit to specific mods (by Thunderstore package name)
dotnet run --project Migrator.csproj -- --limit 5 --execute           # do a small batch first to sanity-check before running the rest
dotnet run --project Migrator.csproj -- --communities valheim,riskofrain2 --execute   # only migrate mods in these Thunderstore communities
dotnet run --project Migrator.csproj -- --skip-modpacks --execute     # skip packages tagged "Modpacks" on Thunderstore
dotnet run --project Migrator.csproj -- --skip-nsfw --execute         # skip packages Thunderstore flags as NSFW
dotnet run --project Migrator.csproj -- --include-deprecated --execute   # also migrate mods marked deprecated on Thunderstore (skipped by default)
```

Always run without `--execute` first and read `migration-plan.csv`. It lists every version that
would get migrated, or skipped and why (already on Hexium, no matching Hexium community, mod
deprecated on Thunderstore, not the latest version, tagged Modpacks, tagged NSFW, whatever).

### Config reference

| Field                         | Purpose                                                                                                                                                                                                                             | Default                |
|-------------------------------|-------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|------------------------|
| `Namespace`                   | Your Thunderstore/Hexium author or team name                                                                                                                                                                                        | *(required)*           |
| `HexiumAuthorization`         | Full `Authorization` header value for Hexium API requests                                                                                                                                                                           | `""`                   |
| `DownloadDirectory`           | Where downloaded package zips are cached                                                                                                                                                                                            | `downloads`            |
| `StateFile`                   | JSON file tracking migration progress, for safe resuming                                                                                                                                                                            | `migration-state.json` |
| `LatestVersionsOnly`          | Only migrate each mod's newest version. Override per-run with `--all-versions` or `--latest-only`                                                                                                                                   | `true`                 |
| `SkipModpacks`                | Skip packages tagged Thunderstore's "Modpacks" category. Override per-run with `--skip-modpacks`                                                                                                                                    | `false`                |
| `SkipNsfw`                    | Skip packages Thunderstore flags as NSFW. Override per-run with `--skip-nsfw`                                                                                                                                                       | `false`                |
| `IncludeDeprecated`           | Migrate mods marked deprecated on Thunderstore instead of skipping them. Override per-run with `--include-deprecated`                                                                                                               | `false`                |
| `OnlyThunderstoreCommunities` | Restrict discovery to these Thunderstore community identifiers only. Override per-run with `--communities id1,id2`                                                                                                                  | `[]` (no restriction)  |
| `OnlyModNames`                | Restrict the plan to only these mod names. Override per-run with `--only mod1,mod2`                                                                                                                                                 | `[]` (no restriction)  |
| `ExtraModCommunities`         | Extra Hexium communities to additionally upload a mod to, on top of its auto-matched ones (mod name -> Hexium community identifiers). Additive, not a replacement. Easiest to set from the desktop app's "Extra Communities" column | `{}`                   |
| `CommunityMapOverrides`       | Manual Thunderstore-community-id -> Hexium-community-id overrides                                                                                                                                                                   | `{}`                   |
| `SkipThunderstoreCommunities` | Thunderstore community identifiers to skip entirely                                                                                                                                                                                 | `[]`                   |

### Community mapping

Thunderstore and Hexium both organize packages per-game "community" (e.g. `valheim`,
`riskofrain2`). The tool matches Thunderstore communities to Hexium communities automatically, first
by identifier then by display name. If a game you mod for isn't matched (Hexium doesn't host that
community, or uses a different identifier), the dry run lists it under "no mapped Hexium community".
Fix it with an explicit mapping in `CommunityMapOverrides`:

```json
"CommunityMapOverrides": {
  "some-ts-identifier": "matching-hex-identifier"
}
```

If you mod for a bunch of games but only care about migrating one or two right now (especially if
most of your other communities don't even exist on Hexium yet), set `OnlyThunderstoreCommunities` or
pass `--communities id1,id2`. That skips discovery for every other community entirely instead of
just filtering the plan afterward, which is the main speedup on an account spread across a lot of
communities. Use Thunderstore's community identifiers here, not Hexium's.

### Cross-posting a mod into extra communities

`CommunityMapOverrides` fixes a wrong match. `ExtraModCommunities` adds a new one, for a mod you
want uploaded somewhere it was never listed on Thunderstore at all (a generic utility mod you also
want visible in a general-tools community, say). It's additive, the mod still goes everywhere it's
normally auto-matched to, plus whatever you list here.

```json
"ExtraModCommunities": {
  "SomeModName": ["some-hex-community-identifier"]
}
```

Each extra community is a full, independent re-upload of that version, because Hexium resolves the
target community from the request's subdomain rather than anything in the submission (more on that
under [Known gotchas](#known-gotchas) below). So a mod
going to 2 communities takes twice as long and counts as 2 uploads against Hexium's rate limit, not
1. If some communities succeed and others fail in the same run, only the failed ones get retried
next time.

The desktop app's Mods list has an "Extra Communities" column, click a mod's cell there to pick from
a checklist instead of editing JSON by hand.

### Resuming / re-running

Every download and upload is tracked in `migration-state.json`. If the tool gets interrupted, or a
specific upload fails (bad zip, rate limit, whatever), just re-run with `--execute` and it skips
anything already uploaded and retries the failures. Downloaded zips are cached under
`downloads/<namespace>/<mod>/<version>.zip` and never get re-downloaded once present, so that folder
doubles as a local backup of everything you've published.

### Rate limits

Hexium enforces server-side upload rate limits: no more than 3 uploads of the same mod within a
5-minute window, and no more than 10 uploads total (across all your mods) within a 10-minute window.
The tool paces uploads client-side to stay under both automatically, so a large `--all-versions` run
on a catalog with hundreds of versions can take several hours. That's expected, not a hang.
`--latest-only` (the default) rarely hits this since it's one upload per mod.

Thunderstore's own APIs are rate-limited too (HTTP 429), and the tool retries those automatically
with backoff during discovery.

### Performance

Hexium's upload rate limit is a hard server-side ceiling, nothing client-side can safely go faster
than that without risking a moderator-visible violation, so it's the floor on how fast an
`--execute` run's upload phase can go. Everything around that floor is optimized so it doesn't add
extra time on top:

- Hexium discovery only scans the communities actually in play (the ones your mods are mapped to,
  plus any `ExtraModCommunities`), not every community on your account. Matters most if you've got a
  lot of existing history on Hexium already.
- Downloads from Thunderstore get prefetched in the background, up to 3 at a time, while the upload
  loop is sitting in a mandatory Hexium rate-limit wait. That dead time gets used instead of wasted,
  so by the time an item's turn comes up its zip is usually already cached.
- The desktop app reuses the plan from your last Dry Run if you hit Execute right after without
  changing anything, so it skips a second full discovery pass.

None of this changes upload throughput once uploading actually starts, that's Hexium's limit, not
this tool's. It just cuts out the other overhead sitting on top of it.

## Desktop app

`Migrator.UI` is a WPF GUI over the same engine as the CLI (`Migrator.Core`), same discovery,
rate-limit pacing, resumable state, all of it. It's for anyone who'd rather click through a
migration than edit JSON and remember flags.

![Main window](docs/screenshots/main-window.png)

**Quick start:**
1. Run it: `dotnet run --project Migrator.UI/Migrator.UI.csproj` (or use a published exe, see
   below). If an `appsettings.json` sits next to the app it loads automatically; otherwise use
   **Open config...** or just start filling in the form.
2. Fill in **Namespace** and paste your **Hexium Auth Token** as-is from Hexium's API token page,
   the `Bearer ` prefix gets added automatically.
3. Tick whichever of **Latest version only** / **Skip modpacks** / **Skip NSFW mods** / **Include
   deprecated mods** apply. Deprecated mods are skipped by default (same as Thunderstore itself),
   check **Include deprecated mods** if you want them anyway.
4. Click **Discover my communities & mods**. This previews everything immediately, no dry run
   needed. Communities and mods sit side by side instead of behind tabs so you can actually see how
   they relate: **Communities** on the left lists every Thunderstore community your mods are in,
   paired with its auto-matched Hexium community (untick any you don't want, fix a wrong match via
   the dropdown, or use **Select all**/**Select none** to narrow down fast). **Mods** on the right
   updates live to show only mods in a currently-ticked community, with its own tickbox, a **Flags**
   column (Deprecated/Modpack/NSFW), an **Extra Communities** column (see
   [Cross-posting](#cross-posting-a-mod-into-extra-communities) above), a name search box, and its
   own Select all/none.

   ![Communities and Mods panel](docs/screenshots/communities-and-mods.png)

5. Every section (Configuration, Communities & Mods, Run, Plan, Log) collapses, click the header.
   Plan and Log start collapsed since they're empty until something's run, and both pop open on
   their own the moment you click Dry Run or Execute. Drag the bars between panels to resize them.
6. Click **Dry Run** to see the plan and counts without touching anything network-write-side. Click
   **Execute** once you're happy with it, progress streams into the log and plan grid live, and
   **Cancel** stops cleanly at any point (already-uploaded versions stay uploaded, re-running picks
   up where it left off, same as the CLI).
7. **Save config...** writes an `appsettings.json` you or the CLI can reuse later, including your
   community and mod selections.

![Extra Communities dialog](docs/screenshots/extra-communities-dialog.png)


Hover any field, checkbox, or button for a tooltip explaining what it does.

### Building a standalone exe

No .NET runtime required on the machine that runs it:

```
dotnet publish Migrator.UI/Migrator.UI.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
```

You end up with a single `publish/ThunderstoreToHexiumMigrator.exe`, copy it anywhere and run it
directly. Drop an `appsettings.json` next to it and it'll auto-load on startup.

In Rider, publishing from the IDE uses whichever project the active "Publish to folder" run
config targets. If you've got both `Migrator` (CLI) and `Migrator.UI` (desktop app) configs, make
sure you're running the one pointed at `Migrator.UI` - publishing the CLI gives you a console exe
that flashes and closes immediately if you double-click it, which is normal console behavior, not a
bug.

### Releases

Pushing a tag like `v1.0.0` kicks off `.github/workflows/release.yml`, which builds both the CLI
and the desktop app as self-contained win-x64 single-file exes, zips them up, and publishes a
GitHub release with both zips attached (release notes are auto-generated from the commits since the
last tag). Nothing to do by hand beyond tagging and pushing:

```
git tag v1.0.0
git push origin v1.0.0
```

## Project layout / build setup

- `Migrator.Core` - the actual engine (discovery, plan building, download/upload, rate limiting,
  resumable state). No UI dependency, used by both front ends.
- `Migrator` - the CLI, thin wrapper around `Migrator.Core`.
- `Migrator.UI` - the WPF desktop app, same wrapper idea but with a GUI.
- `Directory.Build.props` / `Directory.Packages.props` - shared MSBuild settings (nullable,
  implicit usings, etc.) and central package versions, so the three projects don't repeat
  themselves.
- `.editorconfig` - matches the style already used throughout (file-scoped namespaces, that kind of
  thing).

`appsettings_example.json` gets copied next to the build output for both the CLI and the desktop
app, so there's always a template sitting right next to whichever exe you're running.

## How it works

1. **Discover** - streams the sitewide `/api/experimental/package-index/` NDJSON to find which mods
   are owned by `Namespace`, looks up each one's `community_listings` to see which game communities
   it's in, then fetches the community-scoped `v1/package/` listing only for that small set of
   communities (instead of every community on the host, some of which are hundreds of MB of JSON)
   to get full version history with direct download URLs.
2. **Diff** - for each Thunderstore version, checks whether the mapped Hexium community already has
   that exact `version_number`. If so, it's skipped, which is what makes "Hexium is already newer
   for some mods" safe: existing Hexium versions are never touched or overwritten. Mods marked
   deprecated on Thunderstore get skipped entirely.
3. **Download** - pulls the package zip straight from Thunderstore's CDN, unmodified.
4. **Upload** - uses Hexium's experimental multipart upload flow (`initiate-upload` -> PUT each part
   -> `finish-upload` -> `submit`), which mirrors Thunderstore's own upload API. The zip gets
   re-submitted byte-for-byte, so its existing `manifest.json`/icon/README already satisfy Hexium's
   package format. Hexium (like real Thunderstore) resolves the target community from the request's
   subdomain (`https://{community-slug}.hexium.gg/`), not from anything in the submission body, so a
   version going to multiple communities does the full initiate/upload/finish/submit cycle once per
   community, against that community's own subdomain (see the first bullet under
   [Known gotchas](#known-gotchas) below).

## Known gotchas

- **Per-community subdomains, not a `communities` field**: Hexium figures out which community a
  submission belongs to from the subdomain the request goes to
  (`https://{slug}.hexium.gg/api/experimental/...`), same as real Thunderstore
  (`kerbalspaceprogram.thunderstore.io` etc). Their experimental submit endpoint doesn't read a
  `communities` list from the body at all, that field is just ignored. I found this out the hard way
  mid-development: an early version sent one upload+submit call listing every target community, and
  it happened to "work" only because every test mod's targets were all the same single community.
  The fix is that `MigrationRunner.ExecuteAsync` does a full, independent upload+submit cycle per
  target community, each against that community's own subdomain, so a version going to 2 communities
  is 2 full re-uploads, not 1 upload with a 2-item list. If Hexium ever rejects a submission with
  "Version X has already been uploaded" for a community that should be new territory for that mod,
  the most likely cause is a request landing on the wrong host (the bare `hexium.gg` primary host
  silently defaults to whatever its fallback community is) instead of the intended community's
  subdomain.
- **401 on first upload**: `HexiumAuthorization` gets auto-normalized (missing scheme prefix gets
  `Bearer ` prepended) whenever a config loads or gets built from the UI form, so this should be
  rare. If it still happens, double check the raw token is actually correct on Hexium's account
  page, the auto-formatting only fixes the shape of the header, not a wrong token.
- **"Invalid dependency format" submit failures**: Hexium's dependency-string validator chokes on
  some legitimate Thunderstore dependency strings, specifically ones where the dependency's
  namespace itself contains a hyphen (`sinai-dev-UnityExplorer-4.8.2`, for example). That's a
  Hexium-side parsing limitation, not something fixable from the migrator without touching the
  package's manifest, which this tool deliberately never does since zips are mirrored byte-for-byte.
  Affected versions show up as `Failed` in `migration-state.json`, safe to leave and retry later if
  Hexium ever fixes their parser.
- **Community list pagination shape differs** between Hexium (`{next, previous, results}`) and real
  Thunderstore (`{pagination: {next_link, previous_link}, results}`), despite both claiming
  Thunderstore-API compatibility. Both get handled in `CommunityListResponse`/`NextLink` in
  `Migrator.Core/Models.cs`.
- **Package-index gzip decoding**: Thunderstore's `/api/experimental/package-index/` 302-redirects to
  a gzip file that `HttpClient` won't auto-decompress unless `AutomaticDecompression` is set on the
  handler (already handled in `Migrator.Core/ModRepositoryClient.cs`'s constructor).
- **Categories**: Hexium submissions get the union of categories/tags the mod had on Thunderstore.
  Hexium might not recognize all of them, or might need per-community categories set manually
  afterward through the web UI, so check a couple of migrated mods after the first batch.
- Uploads are basically irreversible since they publish publicly on Hexium. Use `--limit` for a
  small first batch and go check hexium.gg before letting it run over your whole catalog.
