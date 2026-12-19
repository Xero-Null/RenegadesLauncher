# Self-update guide

How `RenegadesLauncher.exe` keeps **itself** current, using GitHub Releases as the place the
bytes live.

This is a different problem from patching the game, and it is worth saying so plainly: the patch
engine decides *what a Renegades install should contain*. Self-update decides *which program is
standing in front of you*. Game content is not touched by any of this, and nothing here may ever
name a game file.

The shape: **a second, tiny exe does the replacing.**

---

## 1. The two problems that are not optional

Everything in this design exists because of two facts. Neither is a security opinion.

**A running exe cannot be replaced by itself.** Windows memory-maps the image of a running
executable and every dll it has loaded, and opens them without share-delete. You cannot overwrite
or delete `RenegadesLauncher.exe` while `RenegadesLauncher.exe` is running. You *can* **rename**
it. That single asymmetry is the whole trick, and it is why an updater has to be a process that is
not the thing being updated.

**A half-finished update is worse than an old version.** If the old files are removed before the
new ones are proven present and correct, any interruption — power loss, killed process, disk full,
antivirus holding a file — leaves a game folder with **no launcher at all**. The old launcher at
least ran. This is the same lesson `BlobDownloader` already encodes for game blobs: write to
`.part`, verify the hash, commit with `File.Replace` so the working file is never absent.

The rule that follows, and it is the one rule to memorise: **stage everything, verify, then swap.
Never delete-then-copy.**

---

## 2. Architecture

Three moving parts, two of them new.

```
src/Renegades.Launcher/      what players double-click. Unchanged in role. One addition: it can
                             notice an update is available and hand off.
src/Renegades.SelfUpdater/   NEW. RenegadesSelfUpdater.exe. net48, zero NuGet dependencies.
                             Owns: the check, the download, the verify, the swap, the cleanup.
src/Renegades.Update/        NEW. netstandard2.0, zero package references. The thinking, as data:
                             version compare, the swap plan, what counts as a valid package.
tests/                       exercises Renegades.Update, same as the engine is exercised.
```

**Why a separate exe, and why a separate *project* for the logic.**

A separate exe buys two things. The obvious one is the file lock: the updater is not the launcher,
so the launcher's exe, its `.config` and its dlls in `RGDLLS\` are not locked by it. The more
valuable one is recovery: **if `RenegadesLauncher.exe` is broken, a second program can still fix
it.** A self-updating launcher cannot survive its own bug — the code that would repair it is the
code that is broken. An updater that is small, boring and independent can.

The shared library exists for the opposite reason: don't let two copies of "is this version
newer?" and "which files move where?" drift apart, which is the same argument that puts one
manifest definition in `Renegades.Patching` instead of two.

**Why the updater carries no NuGet dependencies.** `Renegades.Patching` pulls in
`System.Text.Json`, and any dependency the updater *loads* becomes a locked file in `RGDLLS\`
that the updater then has to fight to replace. A dependency-free updater loads nothing from the
install folder, so **every** file it swaps is unlocked by it. It uses only what is in the
framework: `HttpClient`, `System.IO.Compression` (`System.IO.Compression` +
`System.IO.Compression.FileSystem` references for `ZipFile`), and for the one GitHub payload
either `DataContractJsonSerializer` (in `System.Runtime.Serialization.dll`, already framework
surface) or a deliberately tiny scanner. If that gets painful, the honest alternative is
`System.Text.Json` plus **its own** private `RGDLLS` folder under the updater — never sharing the
launcher's, because that is the folder being swapped.

Keep the updater's window optional and dumb; the decision code lives in `Renegades.Update`, where
it is testable without a display or a network.

### Naming is permanent — choose it before the first release

`RenegadesSelfUpdater.exe` is the name used here, for consistency with `RenegadesLauncher.exe` and
because it is legible in Task Manager among a folder full of game files. Whatever is chosen, the
**launcher has to know the filename to start it**, and launchers already in players' hands cannot
be told. Rename it now, in code, not after the first release.

---

## 3. The sequence

1. Player runs `RenegadesLauncher.exe`, as always. Do not change what players double-click.
2. The launcher **asks the updater** — `RenegadesSelfUpdater.exe --check-remote` — and branches on
   the exit code: 0 nothing to do, 3 an update is available, 1 could not tell. It does not do the
   check itself. The updater owns the check, the download and the install, so a launcher that grew a
   second copy of that logic would eventually disagree with the program that actually installs.
   If this folder has no updater in it yet — every install that has not been through the bootstrap of
   §10 — the launcher says nothing at all. A warning at every launch would train players to ignore
   warnings, and the absence is ordinary rather than a fault.
3. If the answer is 3, the launcher shows the updater's own sentences in its log, then prompts — "close and
   update" or "no, play anyway" — and on the first answer starts `RenegadesSelfUpdater.exe --update`,
   passing the install folder, then **closes its own window**. Closing is what lets go of the folder: the
   mutex, and the exe and dlls this process has loaded. The offer is skipped, with one log line saying why,
   if a patch apply is in progress; and once the player has agreed to the handoff, nothing may ask them
   again on the way out, because the second answer would be given without being read (§13, "what step 5
   caught").
4. The updater fetches the release package into staging (§4), verifies it (§7), and unzips it there.
   Nothing in the install is touched yet, and no lock is taken — which is what lets the launcher still be
   holding it while the download runs.
5. Now the updater takes the install mutex (§8), waiting a few seconds rather than refusing outright,
   because the launcher it was started by is on its way out at this exact moment. If nobody lets go, it says
   so and changes nothing, leaving the staged package for the next attempt.
6. The swap, per file (§8). Then re-check: every installed file is byte-identical to the staged one (§9).
7. The updater updates **itself** (§8), relaunches `RenegadesLauncher.exe` — but only if the game
   is not running (§8) — deletes the `.old` files, and exits.

Failure at any point before step 6 leaves the install exactly as it was. That is the point of the
order.

---

## 4. Where staged files go: `update\` is already reserved

Stage inside the install root, in a folder named **`update`**. `ContentFilter` already lists
`update/**` in `DefaultProtectedPatterns` ([ContentFilter.cs](../src/Renegades.Patching/ContentFilter.cs)),
which means `patchtool scan` will never pick it up as content and the client will never write or
delete anything there. The name is already claimed by the design; use it rather than inventing a
second convention.

Two reasons it must be inside the install folder and not `%TEMP%`:

* **Same volume.** A rename is an atomic metadata operation; a rename across volumes is a copy.
  Staging on a different drive makes the swap slow and interruptible at exactly the worst moment.
* **It is deleted on success.** Leaving a folder full of a second copy of the launcher in the
  player's game folder, in a place they will find it, is clutter that invites someone to run the
  wrong exe.

Staging paths, all four names owned by the updater and nothing else ever deleted recursively:

| path | what lives there |
| --- | --- |
| `update\download\` | the `.part`, the finished zip, the `.sha256` |
| `update\staged.incoming\` | where the zip is extracted, into a folder that was just created and is required to be empty |
| `update\staged\` | the package the installer reads, reached by renaming `staged.incoming` into it |
| `update\staged.old\` | transient: the previous `staged`, renamed aside during that swap and deleted once the new one is in place |

Extracting into `staged.incoming` and renaming is what makes a refused package unable to half-install:
`staged` only ever holds a package that passed every name and content guard, and the rename dance is
undone if the second rename fails. `update\.renegades-staging` sits **beside** those folders, not
inside any of them — anything inside `staged` would be enumerated as a package entry and reported as
a file the launcher does not own. It is a note for a human: what the folder is, that its contents are
safe to delete, and which release was last fetched.

The updater is not the patch engine, so the protected status of `update/**` restricts the launcher,
not the updater.

---

## 5. The launcher has to know its own version — it currently does not

Until step 2 of this document was built there was no `<Version>` anywhere in the solution, so the exe
reported an unstamped default. Without a real version, "is the release newer than me?" is
unanswerable, and that is the first question self-update asks. It is stamped in
`Directory.Build.props` now; what follows is why it is done that way.

* Set `<Version>` **once**, in `Directory.Build.props` at the root, and let the tag drive it: CI
  builds with `-p:Version=1.4.0` for tag `v1.4.0`.
* One stamp for the whole solution rather than one per project, because the deliverable is one folder
  a player copies whole. The exe references its `RGDLLS\` dlls by assembly version, so a 1.4.0 exe
  beside 1.3.0 dlls does not start - it fails assembly resolution. Per-project versions make that
  reachable by accident; a single shared version does not. It also makes a half-finished swap
  loud rather than quiet, which is what §9's recovery depends on.
* Compare the **numeric parts** of the file version, left to right. Never compare version strings,
  and never substring-match a tag name — the same discipline `Manifest.cs` states for `build`
  ("Comparison is numeric, never substring").
* Read the version **from the file on disk**, not from a state file
  (`FileVersionInfo.GetVersionInfo(exePath)`). `launcher-state.json` records what the *patch*
  engine believes; a launcher version recorded there could describe a file that failed to swap.
  The truth about "which launcher am I" is the bytes on disk.
* Use `FileVersion`/`AssemblyVersion` for the comparison, not `ProductVersion`: SDK builds stamp
  `InformationalVersion` as `1.4.0+<commit>`, and that `+<commit>` will not parse. This is not
  theoretical - the built artifacts here report `FileVersion=1.0.0.0` and
  `ProductVersion=1.0.0+c18a065e…`. `InstalledVersion` reads `FileVersion` first and falls back to
  `ProductVersion`, and `ReleaseVersion` strips `+metadata` so the same release never compares
  unequal to itself across two builds.
* Reading "unknown" must stay distinct from reading `0.0.0`. An install whose version cannot be read
  has to be offered the update - that is how a broken install gets fixed - and a fabricated zero
  would also do that, but for the wrong reason, while quietly making a genuinely current install look
  ancient forever. `VersionRead.IsKnown` is how that distinction survives to the decision.
* The launcher prints its own version on the existing `this install:` state line rather than in a
  startup banner, deliberately: the comment above `OnLoadChecks` rules out boot chatter about the
  program, and the state line is about the install, which is also the line a support thread reads.
  There is no title bar to put it in - the window is borderless and the wordmark is artwork.
* Keep `app.manifest`'s `assemblyIdentity version` in sync for tidiness; .NET does not read it,
  but a mismatch is the kind of thing that wastes an hour.

---

## 6. Asking GitHub what the newest release is

The plan in this section changed once the route was tried rather than assumed, and the version that
shipped is the simpler one. **The check does not use the REST API.** It asks the web page:

```
GET https://github.com/Xero-Null/RenegadesLauncher/releases/latest
```

and reads the answer out of the `Location` header of the redirect. Verified against the real repo on
2026-12-19:

* a release exists → **302** → `…/releases/tag/v1.4.0`, so the tag — and therefore the version — is
  the redirect target;
* no release exists → **302** → `…/releases`, which is a different answer and not an error, so
  "this repository has no published release yet" is a state the updater can name instead of
  reporting as a failure.

That single hop buys three things the API route would have cost:

* **No JSON parsing and no NuGet packages.** `Renegades.Update` still has zero `PackageReference`s;
  the version is a path segment, not a field in a payload.
* **No 60-requests-per-hour ceiling**, because that limit belongs to `api.github.com`. This is the
  page a player's browser would fetch.
* **A `200` where a `302` was expected is itself information**: something between the updater and
  GitHub is rewriting the answer — a hotel wifi page, a captive portal, a filter — and the updater
  says so rather than trying to read a tag out of HTML.

The API facts are still worth keeping on record, because a later reader may wonder why this section
does not use them: `api.github.com` requires a `User-Agent`, `latest` means newest *non-draft,
non-prerelease*, and `assets[].digest` does not exist — GitHub will not hand you a hash to pin,
which is §7's problem and the reason the release carries its own `.sha256` asset.

What did not change is how the **package** arrives:

`https://github.com/<owner>/<repo>/releases/download/<tag>/<name>` answers **302** to a signed
`release-assets.githubusercontent.com` URL that expires in about an hour. (The older docs named
`objects.githubusercontent.com`; that is not what this repo's assets redirect to.) So every attempt
re-requests the stable `/releases/download/` URL and never caches the redirect target. The asset
host does honour `Range`, which is what makes `.part` resume worth having.

`HttpTransport` ([Transport.cs:102](../src/Renegades.Update/Transport.cs)) sets
`AllowAutoRedirect`, a `User-Agent`, `AcceptEncoding: identity`, and the Win7 SP1 TLS 1.2 fix, and
`ReleaseFeed` calls `TransportSecurity.Ensure()` before it asks anything. The updater carries its own
copy of that transport rather than referencing the patch engine, so the two stay independently
deployable.

**Pin the repo, not just the host.** `ReleaseFeed` keeps the owner and repo as compiled-in
constants, accepts only `github.com` over https — plus a loopback `http://` base for the tests, and
nothing else in between — and re-validates the tag and asset name before either is put in a URL.
There is deliberately no `--repo` switch. The allow-list constrains file *names*; the pinned
owner/repo is the only thing between "some GitHub repository" and arbitrary code running as the
player, so the one knob that could point it elsewhere is the one knob that does not exist.

---

## 7. Trust: what "verified" can and cannot mean

Be precise about what each option defends against, because two of them defend against accidents
and one defends against an attacker.

| Level | What it catches | What it does not |
|---|---|---|
| HTTPS to the pinned repo | accidental corruption in transit, a stray redirect | anything on the GitHub side |
| + a `.sha256` asset in the same release, compared locally | a truncated or corrupted download, a wrong asset | **a swapped release** — the hash came from the same mutable place as the file |
| + a hash signed by the launcher's existing RSA key | a swapped release, a re-uploaded asset, a compromised release editor | — |

A GitHub release **tag is mutable**: whoever can edit releases can re-upload an asset under the
same tag. So a hash that arrives from the same release as the bytes proves only that the download
completed, not that the download is what you published.

**Where this design lands for v1:** do the HTTPS + pinned-repo + local `.sha256` check. That
catches every failure players will actually hit (half a download, a corrupt zip, the wrong asset)
and adds nothing to maintain. The signature layer is a real upgrade, not a formality, and it is
cheap to add later because the machinery already exists: `manifest.json` already carries a
`selfUpdate { build, url, sha256 }` block
([Manifest.cs:90](../src/Renegades.Patching/Manifest.cs)) and the validator already checks it
([ManifestIo.cs:180](../src/Renegades.Patching/ManifestIo.cs)). Nothing consumes it yet. When the
extra guarantee is wanted, the signed manifest points at the GitHub URL and the same swap code runs.

One trap if that upgrade is ever taken: a manifest whose `schemaVersion` exceeds
`MaxSupportedSchemaVersion` is currently a hard error that makes the whole feed unusable
([ManifestFeed.cs:142](../src/Renegades.Patching/ManifestFeed.cs)) — which would block the very
self-update that fixes it. If that path is taken, the `selfUpdate` block must be readable by every
launcher already in the wild, forever.

---

## 8. Swapping the files

The deliverable is a **folder**, not one file: `RenegadesLauncher.exe`,
`RenegadesLauncher.exe.config`, and every dll in `RGDLLS\`. So the swap is a set of files, each
with a different lock status.

Per file, the updater chooses one of:

1. **Not locked** (`RenegadesLauncher.exe.config`, any dll the running processes have not loaded):
   `File.Replace` new-over-old. The old file is never absent.
2. **Locked** (the running launcher's exe, and any dll it loaded): `MoveFileEx` rename
   `X` → `X.old`, then copy the new `X` into place. Renaming a running image is permitted; deleting
   it is not, so it goes to `.old` and the **next** instance deletes it.
3. **Rename refused** (some antivirus and some filesystems): fall back to `MoveFileEx` with
   `MOVEFILE_DELAY_UNTIL_REBOOT`, which completes at next boot, and tell the player the update will
   finish on restart. This must be a last resort and it must be reported, never silent.

Order matters: copy the **new files in first** for the unlocked ones, then do the rename dance for
the locked ones, so there is no moment where the folder holds neither.

**The updater updating itself.** A process cannot delete its own image, so the same rule applies
one level up: the running `RenegadesSelfUpdater.exe` renames itself to
`RenegadesSelfUpdater.exe.old`, puts the new one in place, launches the new one, exits; the new one
deletes the `.old`. Same filename every time, nothing left in the game folder, no versioned-name
litter. The alternative (versioned filenames, `RenegadesSelfUpdater-1.4.0.exe`) is lock-free but
leaves old copies around and needs a pointer to which is current — not worth it here.

**The mutex must be one definition.** `InstallGuard.MutexNameFor(gameRoot)`
([InstallGuard.cs:32](../src/Renegades.Patching/InstallGuard.cs)) is what stops two launchers
patching one install at once. The updater needs the *same* key, but it must not reference
`Renegades.Patching` (§2). So move the mutex-name derivation into `Renegades.Update` (no deps,
`netstandard2.0`), have `InstallGuard` call it, and have the updater call it too. One definition,
not two that can drift — and the drift would be silent, which is the worst kind: the updater
would happily swap files under a launcher mid-apply.

**The game client does not lock launcher files.** It is a separate 32-bit process with no
dependency on them. But the launcher refuses to run while the game runs
([LauncherForm.cs:924](../src/Renegades.Launcher/LauncherForm.cs)), so after a swap the updater
should relaunch the launcher **only if the game is not running**. If it is running, the swap
already happened; the player gets the new launcher next time.

---

## 9. Two failure modes worth designing for on purpose

**The update loop.** Updater installs a new launcher; on next start the launcher decides an update
is available; the updater installs it again; forever. It happens whenever the version the launcher
*thinks* it has disagrees with the version that actually landed. Both guards: compare against the
version **on disk** (§5), and have the updater, after swapping, re-read what it installed and
confirm it matches the release it meant to install. If it does not, that is a reported failure, not
a silent retry.

**A half-swap that survived.** A crash during step 6 of §3 can leave a new exe beside an old
`RGDLLS\`, which may not even start. Detection is the same on-disk check: an updater that runs and
finds a staging folder under `update\` with a complete, verified package should offer to finish the
job rather than start over, and the launcher that cannot start at all still has the updater as a
route out — which is the argument for the second exe, cashed in.

Also, plainly: **hash mismatch is not retried**, exactly as in `BlobDownloader`. The same URL
serves the same bytes; hammering it four times only delays the real message, which is that the
release and the checksum disagree.

---

## 10. Bootstrap: settled by the fact that there is nobody to bootstrap

The question this section used to pose — how does the first `RenegadesSelfUpdater.exe` get into a
folder that has no updater in it? — has no players attached to it. As of December 2026, nobody
outside the developer's own machines has the launcher at all. There is no population to convert, so
the answer is the ordinary one:

**The first copy a player ever gets is the release zip, and that zip already contains the updater.**
`RenegadesSelfUpdater.exe`, its `.config` and the root `Renegades.Update.dll` are three of the sixteen
files the release tool puts in. An install made from a release has self-update from its first start,
and every install made after that keeps it, because the updater ships inside every package that
updates anything.

Two rules take the place of the bootstrap decision.

**One owner per file.** The patch feed owns game content; the release owns launcher files. Neither
should ever deliver the other's, for two reasons that are both quiet failures:

* `ContentWithdrawal` deletes paths that a later manifest stops naming. A manifest that once named
  `RenegadesSelfUpdater.exe` and later dropped it would delete the updater from every install — and
  an install with no updater cannot be told it lost it.
* A feed serving an older `RenegadesLauncher.exe` re-creates the loop the release tool exists to
  prevent: the player takes the newer release, the next patch puts the older exe back, and the same
  update is offered forever.

The update side enforces its half — the allow list in `PackageLayout` refuses any package that names
a game file. The patch side enforces the other half: `ContentFilter` appends `LauncherOwnedPatterns()`
to `DefaultProtectedPatterns` ([ContentFilter.cs:56](../src/Renegades.Patching/ContentFilter.cs#L56)),
and that list is written from `PackageLayout` instead of spelled out a second time, so "what a release
ships" and "what the content feed must never ship" are the same list and cannot drift. A
`patchtool scan` run in a folder that happens to have the launcher installed now skips those files,
`ManifestIo.Validate` refuses a manifest that names one, and the planner and the applier will neither
fetch nor delete one.

That refusal is retroactive in its effect, which is the only reason it was worth pausing on: if some
manifest published in the past named a launcher file, every client running a launcher built from this
code would start rejecting that manifest. Checked first — the live manifest at
`patches.swgrenegades.com/manifest.json` names exactly one file, `rg_patch_0026.tre`, and no launcher
file has ever been published — so nothing any player already has becomes invalid. Note that the rule
reaches the patch tool only when that tool is rebuilt from this code: the list lives in this library,
and an older `patchtool` still carries the older one.

**Distribute the whole layout, or nobody self-updates.** If the launcher ever reaches a player
through a route other than the release zip — a CDN copy, a forum attachment, a mirror — that copy has
to be all sixteen files. A lone `RenegadesLauncher.exe` beside an `RGDLLS\` folder patches the game
beautifully and can never update itself, because there is no second program in the folder to take
over while it is not running.

---

## 11. Publishing a release

There is no publishing pipeline, on purpose. A release here is two files and a tag, and the person
who makes it is the person who decides it is worth making. What is automated is the part that can go
wrong quietly — the version number and the shape of the zip — and what is left to a human is the part
that is a decision.

**`release.ps1`** at the repository root does the four steps, in order:

```
.\release.ps1 -Bump patch        # 1.0.0 -> 1.0.1, the usual case
.\release.ps1 -Bump minor        # 1.0.1 -> 1.1.0
.\release.ps1 -Version 1.0.0     # say the number instead of bumping it
```

1. writes the new number into `<Version>` in `Directory.Build.props`, which is the one place the
   whole solution's version lives;
2. `dotnet build -c Release`, so the launcher exe, every `RGDLLS\` dll, the updater exe and the
   updater's root copy of `Renegades.Update.dll` are all stamped from that number;
3. hands the build to **`tools/Renegades.ReleaseTool`**, which writes
   `dist\RenegadesLauncher-v1.0.1.zip` and `dist\RenegadesLauncher-v1.0.1.zip.sha256`;
4. prints the tag to create and the two files to upload.

Nothing is pushed, tagged or uploaded by the script. If the build or the packaging fails,
`Directory.Build.props` is put back the way it was, so the repository never claims a version that
was never released.

**Why the packaging is a program and not a zip command.** Four ways to get a release zip wrong are
invisible until a player's update fails, so `Renegades.ReleaseTool` checks all four and refuses to
write anything if one of them is true:

* the asset names come from `ReleaseFeed.ZipAssetName`/`Sha256AssetName` — the same two functions the
  updater calls when it asks GitHub what to download;
* every assembly this solution built has to report the release's version, as its assembly version
  (which is what lets the launcher find its dlls at startup) **and** as its file version (which is the
  number the launcher shows and the update check reads off disk). A zip uploaded under `v1.0.2` whose
  files say `1.0.1` offers players the same update for ever — they install it, the launcher still says
  `1.0.1`, the next start offers `1.0.2` again. That loop is the worst failure this can ship, and it is
  the one a hand-made zip falls into;
* the package is run through `PackageArchive.Validate` — the updater's own allow-list check — before it
  is offered for upload, so a package the updater would refuse never leaves the build machine;
* the two required copies of `Renegades.Update.dll` (the launcher's in `RGDLLS\`, the updater's at the
  root) have to be byte-identical, or the two programs disagree about what may be written to a player's
  folder.

Then the publishing itself, by hand on github.com:

1. Commit the `Directory.Build.props` change and tag that commit `v1.0.1`. The tag has to point at a
   commit, because the tag is the only record of what these bytes were built from. `release.ps1` says
   so out loud when the checkout is dirty.
2. Create a release from that tag, **not a draft**: a draft is invisible to players, and "this
   repository has no published release yet" is a state the updater reports as its own answer.
3. Upload **both** files, renamed by nobody. A release whose zip is called
   `RenegadesLauncher-v1.0.1.zip` and has no `.sha256` beside it is a release the updater will not
   download, and it will say why.

Nothing here needs the signing key, and no publishing step ever will. The key and `patchtool publish`
live in the sibling `../RenegadesPatcher`, which is not in this checkout and not in this GitHub repo —
deliberately (`*.private.json` is gitignored; the README states the key lives only on the publish
machine). If the §7 signature layer is ever wanted, the manifest bump and signing stay a local
`patchtool` step, or become a deliberate decision to put the key somewhere shared — which contradicts
the stated rule and should be a decision, not a shortcut.

The zip layout is part of the format forever: the swap extracts it onto the install root, so a
zip that nests everything under `publish/` will quietly install files in the wrong place. The tool
writes the layout from the build outputs and validates it before swapping; a player's updater does the
same on arrival.

---

## 12. Tests to write

The project's testing culture is "real sockets over `HttpListener`, not mocks"; hold that line
where it pays.

Pure logic in `Renegades.Update`, unit-testable with no network:

* version compare: `1.4.0` vs `1.4.0` (no update), `1.4.0` vs `1.3.9`, `1.10.0` vs `1.9.0`
  (the one that breaks string compares), `1.4.0` vs `1.4.0.1`, malformed input
* swap planner: given a package layout and an install layout, which files replace, which go to
  `.old`, which are refused
* package validator: a zip nested under `publish/` is refused; a missing `.exe.config` is refused;
  a package that names a game file or a protected path is refused outright

Against a local `HttpListener` shaped like GitHub (`LocalGitHub`, driven by the shipping
`HttpTransport` rather than a second fake):

* the tag comes back from the `releases/latest` redirect; a **relative** `Location` joins onto the
  repo path instead of replacing its last segment
* "no published release" is reported as its own state, not as an error, and a `200` instead of a
  `302` is reported as someone rewriting the answer
* a redirect to another host is refused; so is any base URL that is not `github.com` or loopback
* the checksum is fetched **before** the large file, so a release with no checksum never transfers
  a package nobody can verify
* a connection cut mid-download resumes at the offset the part file actually reached — not at the
  offset the server meant to send, which is why that test asserts "a tail", not "half"
* a server that ignores `Range` and answers the whole file restarts the part from zero instead of
  splicing a duplicate into the middle
* a hash mismatch ends the attempt, deletes the poisoned part, and retries nothing
* a checksum file naming a *different* build still gets compared to the bytes, and the mismatch is
  named in the output instead of being silently swallowed

Also pure, no network: the archive guards. A `..` entry is refused and nothing is written outside
the destination at all; a wrapper folder (`publish\…`) is refused with the one sentence that names
the builder's mistake; a text file wearing the name `RenegadesLauncher.exe` is refused, because a
symbolic link stored in a zip arrives as a text file holding its target and would otherwise install
as a launcher that does not start; declared-size and entry-count caps are parameters so a test can
watch them trip.

And the exit codes themselves are pinned by a test (`UpdaterExit`: 0, 1, 2, 3, and the launcher's own
−1 for "there was no answer"). The values are the outward-facing part of the contract — the launcher in
a player's folder is whatever version that folder has always had, and it has to read the answer from an
updater that may be newer than it is.

Then one manual smoke test on a real folder, on **Windows 7 SP1** (the floor this project
targets), with the game installed and the launcher running, plus one with the game running so the
no-relaunch path is exercised. Also one killed-mid-swap, and the next run's recovery from it.

---

## 13. Build order

1. **`Renegades.Update`** — ✅ built. Version compare (`ReleaseVersion`), mutex-name derivation
   (`InstallLock`, which `InstallGuard` now delegates to), swap planner (`SwapPlanner`), package
   validator (`PackageValidator`), plus `PackageLayout` for what a package may contain.
2. **Version stamping** — ✅ built. `<Version>` in `Directory.Build.props`, read off disk by
   `InstalledVersion`, printed on the launcher's `this install:` line. Verified end to end: a
   `-p:Version=1.4.0` build stamps exe and dlls alike, and the exe reads its own `1.4.0` back.
3. **`RenegadesSelfUpdater`** — ✅ built, and ✅ proved by hand on a real 2.8 GB install
   (`RenegadesSelfUpdater.exe`, console, no network: `Program` / `SwapRunner` / `RealInstall`).
   Two rules that live here rather than in `Renegades.Patching` because both programs must give the
   same answer and cannot reference each other: `GameProcess` (which processes mean "in-game") and
   `InstallAccess` (is the folder writable — and the answer is "move the game", never "elevate").
   `--install / --staged / --check-only / --force / --no-relaunch / --finish`.
4. **The check and the download** — ✅ built and ✅ proved end to end against a real game folder.
   `ReleaseFeed` (the redirect check), `ReleaseDownloader` (checksum first, then the zip),
   `PackageArchive` (zip → staged folder, with the name and content guards), and `PartDownloader`,
   the `.part`/`Range`/hash-before-commit rules that `BlobDownloader` now shares instead of
   near-copying — the two downloaders had already started drifting in their wording, and one set of
   rules cannot drift from itself. Pinned repo, `.part` resume, sha256 verify, unzip into `update\`,
   and the staged folder is **cleared after a successful apply**: a stale package in `update\staged`
   looks like a pending downgrade to the next run, and a "refused, older than what is installed"
   message nobody can explain is a support thread waiting to happen.
   The updater's contract, since step 5 depends on it:
   `--check-remote` (exit 0 up to date or nothing published, 3 an update is available, 1 could not
   tell), `--fetch` (download and stage, install nothing), `--update` (both). **A check and a
   download take no install lock** — the launcher still holds it at the moment it asks the question —
   and neither writes anywhere but under `update\`. Only the swap takes the lock.
5. **The launcher handoff** — ✅ built and ✅ proved end to end. The launcher asks
   `RenegadesSelfUpdater.exe --check-remote --install <its own folder>` over hidden pipes, branches on the
   exit code (0 nothing to say, 3 an offer, anything else a warning that quotes the updater's own sentences),
   and on Yes starts `--update` in a window the player can watch and then **closes itself** instead of
   waiting. Timings from a real run: the offer is on screen 0.6 s after the window opens; 2 ms after the
   answer the dialog is gone, 245 ms later the updater has been asked to install, 905 ms after boot the
   launcher process is gone and the folder is let go; the whole update took 2.2 s. The updater's 3 s
   patience for the lock is comfortable, because the download happens before the lock is ever wanted.
6. **Making a release** — ✅ built and ✅ proved. `release.ps1` bumps the version, builds and packages;
   `tools/Renegades.ReleaseTool` writes the zip and its `.sha256` and refuses a package the updater
   would reject. Publishing itself stays a human step (§11).
7. **The first release.** The bootstrap question in §10 answered itself — nobody has the launcher yet,
   so the release zip is the first copy anyone gets and it already holds the updater. What is left is
   the human step: commit the version, tag it, publish `v1.0.0`, upload the two files from `dist\`.
   §10's other half is settled too: the content feed is now blocked from ever carrying launcher files,
   with tests pinning the two lists together. Nothing about the launcher's own update check reads that
   list, so blocking it cannot interfere with an update.

Steps 1–3 are worth doing even if the GitHub check later becomes the signed-manifest check: the
swap is the hard part and it is identical either way.

### What the first real run caught

The hand run against a real game folder found three things the unit tests could not, and each of
them is a bug that would have shipped:

* **A version check that contradicted the disk.** The plan was to verify a swap by reading the
  version back off the installed file. It reported `RenegadesSelfUpdater.exe says 1.0.1 but the
  package was 1.0.2 — the swap did not finish` on a swap that HAD finished: the same four files read
  back as `1.0.2.0` from a fresh process. `FileVersionInfo` answers from a per-path cache, so the
  process that just replaced a file can be served the answer it cached before replacing it. A check
  that can be wrong this loudly is worse than no check, because people stop believing it. The swap is
  now verified by hashing every installed file against the staged one — immune to the cache, and a
  stronger claim than a matching version stamp.
* **The cleanup could not clean.** `.old` files are deleted only if the name is launcher-owned, and
  `Renegades.Update.dll.old` is not — only `Renegades.Update.dll` is. So the updater swapped itself
  and then announced it would not remove the two files its own rename created, leaving a permanent
  pile of dead exes in every player's folder. Fixed as `PackageLayout.IsOwnBackupPath`: strip the
  `.old`/`.new` suffix and require the remainder to be launcher-owned, which still refuses
  `SWGEmu.exe.old` (the client's updater leaves those behind) and still refuses a package that tries
  to *ship* an `.old` file.
* **A real build emits `RenegadesSelfUpdater.exe.config`,** which the allow list did not know, so the
  first honest package would have been refused by its own validator. Allowed by name — not by
  extension, because the launcher's `.config` holds its binding redirects and a package that can
  write "any .config" can break startup. The test fixture now lists the shipped layout exactly as CI
  will produce it, including the updater's root-level `Renegades.Update.dll`, so the layout under
  test is the layout that ships.

What the run confirmed rather than caught: the lock probe (try to open for write, `FileShare.Read`)
correctly identified exactly two locked files — the updater's own exe and the one dll it loads — and
nothing else; every other file went through `File.Replace`; the handed-off **new** process started,
reported itself as the new version and cleaned up after the old one; and a recursive before/after
inventory of the install showed no deletions, no changed sizes, and additions confined to
`RGDLLS\`, the five root launcher files and the updater's own staging folder.

### What step 4 caught

Step 4 was proved the same way: a fake GitHub on loopback answering the three hops in the shape the
real host answers them, serving a real `RenegadesLauncher-v9.9.9.zip` built with `-p:Version=9.9.9`,
installed into the same real 2.8 GB game folder. 16 files written, 16 of 16 verified byte-identical,
the installed `RenegadesLauncher.exe` then hashing the same as the build output, `update\staged` and
`update\download` both cleared, and no `.old` files left behind. Then a second `--check-remote` said
"up to date — this install is 9.9.9 and the newest release is 9.9.9", which is the whole loop
closing. Six things did not survive contact with it:

* **A guard that could never fire.** The wrapper-folder check measured only the entries it intended
  to accept. A zip nested under `publish\` has *no* launcher-owned entries, so there was never a top
  folder to report, and the one sentence written for the builder's most likely mistake was
  unreachable. The test that was supposed to cover it passed, because the per-entry refusal text
  happens to contain the word "publish". Statistics now run over every *safe* entry, the nesting
  sentence is emitted on its own, and the assertion names that sentence instead of a word.
* **The obvious symlink guard does not exist on the target we test on.** `ZipArchiveEntry
  .ExternalAttributes` is present on `net48` and absent from `netstandard2.0`, which is the asset the
  tests run against — so the shipped rule and the tested rule would have quietly diverged. Replaced
  by a content check that works everywhere: an entry named `.exe` or `.dll` has to begin with an
  executable header. That catches a link stored as a text file holding its target, and also catches
  a README or an error page renamed `RenegadesLauncher.exe`, which the attribute check would not.
* **Resume position is what arrived, not what was sent.** A test that cut a response at 20 000 bytes
  found the part file at 3 946 and the next request asking for exactly 3 946. Aborting a response
  mid-body discards whatever is still in the socket buffers; the updater was right and the assertion
  was wrong. It now claims "a nonzero offset strictly inside the file", which is the property that
  matters and the one that is actually checkable.
* **A confident sentence about a file it had not looked for.** On any download failure the updater
  printed "A partial download is kept and resumed on the next attempt" — including when the download
  had never started, and including the checksum-mismatch case, which *deliberately* deletes the part.
  It now reports which of the two is true, because "go and look in `update\download\`" is a terrible
  instruction for a folder that is empty on purpose.
* **A swallowed explanation.** A checksum file naming a *different* build than the zip being fetched
  was still compared against the bytes, so nothing unsafe happened — but the reason the release would
  never install was thrown away silently. It is a publishing mistake, and the line that names it is
  the difference between fixing it and reinstalling forever.
* **Two .NET Framework traps, both caught at compile time and both worth writing down.**
  `ZipArchive` lives in `System.IO.Compression` while `ZipFile` lives in
  `System.IO.Compression.FileSystem`; referencing only the first compiles happily right up to the
  line that calls `ZipFile.OpenRead`. And `new Uri(base.AbsoluteUri + "/", location)` binds to the
  obsolete `Uri(string, bool)` overload, which fails with an error that names neither the overload
  nor the problem — hence the `_resolveBase` field in `ReleaseFeed`.

### What step 5 caught

Step 5 could not be proved the way step 4 was, for a reason worth stating: nothing can answer "an update
exists" until something is published, and publishing is the step that waits for its owner. So the
question was answered by a stand-in `RenegadesSelfUpdater.exe` that exits with whichever code the test asks
for — and on `--update` it hands the job to the real updater sitting in the same folder, so the download,
the swap, the cleanup and the relaunch are still shipping code. The launcher's window and its dialog were
then read off the screen: the dialog's own text, a photograph of it, the log lines behind it, and the answer
posted to the Yes button as a click rather than as a command.

* **A handoff that a second question could refuse.** The offer is a modal dialog, and a modal dialog pumps
  messages, so a patch can start underneath it. If it did, the launcher's existing "a patch is still
  downloading — close anyway?" prompt would fire *after* the player had already answered Yes to the
  handoff, and a second answer given without being read would leave this window holding the install mutex
  while the updater counted down its seconds and then failed. The close now carries the first answer: while
  a handoff is under way that prompt is skipped, and if the window still fails to close the log says so in
  plain words ("close this window by hand and the updater will finish the job") instead of leaving the
  player with a message about a folder in use and no idea what to do about it.
* **The same number written down in two programs.** The updater kept its exit codes as private constants and
  the launcher began with a literal `3`. Two copies of a contract are one too many — and the way they drift
  is quiet, because the launcher would then read "nothing to do" from an updater that meant "it failed".
  Both sides now use `Renegades.Update.UpdaterExit`, the library they already share, and the numbers
  themselves are pinned by a test.
* **A default that read as an all-clear.** The launcher's holder for the updater's answer started its code at
  0, which in this contract means "up to date". Any path that forgot to fill it in would have been
  indistinguishable from a clean check. It starts at −1 ("there was no answer") instead, which is what
  actually happened in that case.
* **The self-replacement path had never run.** Step 4 installed from an updater started *outside* the game
  folder, so its plan said `0 renamed aside` — the interesting case never happened. Started from inside the
  install, where it is the running process the package also names, the plan correctly picks out exactly the
  two images it cannot write (its own exe, and the one dll it loads), renames them aside, and hands the
  cleanup to the copy it just installed. It also proved what happens when a renamed-aside file is *still*
  in use: Windows declined to schedule it for deletion, the updater said so, named the file, said the next
  update would remove it, and still reported the install as verified — no false claim of tidiness, and no
  dead file left quietly behind.
* **Two paths that had only been argued for.** With the launcher open the whole time, the updater downloads,
  stages, and then refuses the swap, touching nothing and leaving the staged package for the next attempt:
  "the launcher (or another updater) is using this folder. Close it and try again." With the real updater and
  the real repository, nothing published, the boot log comes out exactly as it was — the silence that keeps
  "nothing is announced at launch" true.
* **A harness trap, so the next person does not lose an hour to it.** `--base-url` takes a *repository* URL
  (`http://127.0.0.1:PORT/Owner/Repo`), not a host. Passing the host alone produces "there is no release
  page for /", which is a correct description of a request the caller built wrongly and reads like a bug in
  the check.

### What step 6 caught

Packaging looks like the easy step — "zip the build folder" is one command — and it is where the worst
available bug lives, so the whole step went into a program that can say no.

* **The update loop, found before it could ship.** A zip uploaded under `v1.0.2` whose files still report
  `1.0.1` is a release that never finishes installing: the player takes it, the launcher says `1.0.1`, the
  next start offers `1.0.2` again, forever, and nothing anywhere reports an error. Version numbers appear
  twice in a Windows assembly — the assembly version the loader uses to find the dlls, and the file version
  the launcher shows and the update check reads off disk — and a build can get one right and the other wrong,
  so the tool checks both for every assembly this solution builds. The guard was then made to fire on
  purpose: `Directory.Build.props` set to `9.9.9` with no rebuild, and the tool named all four of its own
  assemblies, twice each, and wrote nothing.
* **A check that would have failed a good build.** The first version sweep said "every dll in `RGDLLS\` must
  report the release version", which is wrong: `System.Text.Json.dll` and its neighbours are NuGet's, stamped
  with NuGet's numbers, and always will be. Only `RenegadesLauncher`, `Renegades.Patching`,
  `Renegades.Update` and `RenegadesSelfUpdater` are this release's to check.
* **A refusal that left a trap in `dist\`.** When the tool refuses, an older zip with the *same name* from an
  earlier run is still sitting there — same name, plausible size, wrong bytes. A folder listing cannot tell
  them apart, and "the zip is right there" is what gets uploaded. A refusal now adds the sentence
  "`RenegadesLauncher-v1.0.0.zip` is still in that folder from an earlier run. It was not made from this
  build, so do not upload it", and a half-written zip is deleted rather than left with a good name.
* **The naming rule escaping into prose.** The script's own instructions started out spelling
  `RenegadesLauncher-$tag.zip` — a second copy of the asset naming rule, which is exactly the drift the
  comment in `ReleaseFeed.ZipAssetName` exists to prevent. The tool now prints the two paths it wrote and the
  script reads them back, so the upload instructions can only ever name files that exist.
* **A checksum file that the updater accepted and everyone else refused.** The `.sha256` was written with
  Windows' `\r\n`. `ReleaseDownloader.ParseChecksum` finds the digest by shape and takes either ending, so
  nothing player-facing was broken — but `sha256sum -c` reports "no properly formatted lines" about it, which
  means the one person who can act on a bad release, the publisher, is the one the file fails for. Now plain
  `\n`, verified with `sha256sum -c` against the zip.
* **The two copies of one dll, checked.** `Renegades.Update.dll` appears twice in the package on purpose (the
  launcher's copy in `RGDLLS\`, the updater's at the root, so neither locks a file inside the folder it is
  swapping). Two copies is only safe while they are the same build, so the tool compares them by hash. Proved
  by dropping the `netstandard2.0` build in place of the `net48` one: same version numbers, same file names,
  different assembly — refused.

What the run proved rather than caught: `release.ps1 -Bump patch` moved `1.0.0` to `1.0.1`, stamped
`1.0.1.0` into the launcher exe, `RGDLLS\Renegades.Patching.dll`, `RGDLLS\Renegades.Update.dll` and the
updater exe, and produced a 16-file package that the updater's own validator accepted. That package was then
served through the loopback GitHub stand-in and installed into the real 2.8 GB test folder by the updater
already inside it: `installed: 1.0.0 → staged: 1.0.1`, 16 operations with exactly two `RenameThenCopy`
(the updater's own exe and the one dll it loads), `verified: 16 of 16 installed files are byte-identical`,
cleanup done by the copy that replaced the running one, and nothing left in `update\` but the marker. The
digest the tool printed was checked with `sha256sum` against the file being served — before the install,
because the updater throws the archive away once the swap verifies, which is the right order for a check the
publisher can still act on. The installed `RenegadesLauncher.exe`, `RenegadesSelfUpdater.exe` and root
`Renegades.Update.dll` were then hashed and matched the build outputs `release.ps1` had produced, byte for
byte. The repository and the test install were both put back to `1.0.0` afterwards.
