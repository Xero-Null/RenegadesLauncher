# Renegades Launcher

A patching utility for the SWGEmu community, built for the SWGEmu Renegades server.

The launcher keeps a Renegades install up to date: it fetches a signed `manifest.json` describing
the patch content the project ships, downloads only what changed, verifies every file by SHA-256
hash, writes the two client config files the client needs, and launches the game.

One line: **one signed `manifest.json` describes everything we ship, every file on the CDN is named
after its own hash, and publishing a patch is a commit plus one command.**

This program is simply a patching utility. It is designed for the SWGEmu community to use for the
SWGEmu Renegades server. It is not affiliated with LucasArts or anyone else.

## Requirements: .NET Framework 4.8, and a game you must already own and install

What you need, in the order you need it:

1. **[.NET Framework 4.8](https://dotnet.microsoft.com/en-us/download/dotnet-framework/net48)** — the
   runtime the launcher is built on and the only one it needs. Windows 10 and 11 already carry it;
   Windows 7 SP1 does not, and a machine without it cannot start the launcher at all, so install this
   first if you are on an older Windows.
2. **A legal copy of the game, installed** — you supply the game; the launcher never provides,
   downloads, or distributes any part of it.

**This launcher does nothing on its own.** It is a patch layer only. To use it you are required to
have a **legal copy of the game installed** — you supply the game, the launcher never provides,
downloads, or distributes any part of it. Without an existing, legally obtained install, the
launcher has nothing to patch and will do nothing useful.

It handles **only the custom `.tre` files this project ships**. It never touches, installs, deletes,
or publishes any `.tre` file that ships with the game (`bottom.tre`, `data_*.tre`, `patch_*.tre`,
`default_patch.tre`, and any other base-client mount). Those files belong to your own install; the
launcher only names them in the generated `swgemu_live.cfg` so your existing client can see the
custom content layered on top.

| | What it is | What the launcher does |
|---|---|---|
| Base-client `.tre` mounts (`bottom.tre`, `data_*.tre`, `patch_*.tre`, `default_patch.tre`) | files that ship with **your** game install | never installed, never deleted, never published; only named in the generated cfg |
| Custom `.tre` trees (`renegades.tre`, `dungeons.tre`, `rg_patch_*.tre`, …) | content **this project** ships | publishes them, mounts them **above** the base block |
| Custom unpacked content in folders the client reads (`string/en/live_motd.stf`, `clientdata/`, `object/`, `sound/`, `music/`, `texture/`, `ui/`) | content this project ships | publishes the files; no mount line needed |
| `swgemu_live.cfg` | shared: `[SharedFile]` is ours, the rest belongs to the install | **merged**: only the `[SharedFile]` section is rewritten, every other section copied through byte for byte |
| `swgemu_login.cfg` | ours (the server address comes from the manifest) | rewritten whenever it disagrees with the manifest — checked at launch, not only on Update |
| `swgemu.cfg`, `user.cfg`, `options.cfg`, `profiles/`, `characterlist_*.txt` | the player's | never written, never deleted |

The workflow is: install your own legal copy of the game, then run the launcher. It adds the
Renegades content on top and writes the two cfg files — it never copies in a game file, and the
launcher rebuilds the patch layer, not the game. `patchtool scan` enforces this: any file whose name
is one of the base-client mounts is refused and reported, so the boundary is checked by the tool,
not just stated here.

## How patching works

* The client mounts `.tre` files in the exact order the cfg lists them, so a newer publish replaces
  an older one purely by where it sits in the mount list. Our trees go above the base block, and a
  patch name carries its slot: the file mounted at `searchTree_00_26` is `rg_patch_0026.tre`. A
  slot, once published, is never reused or renumbered.
* `manifest.json` is fetched over HTTPS; its signature (`manifest.sig`, beside it under that exact
  name) is checked against a public key embedded in the launcher, not read from the game folder.
  Anything signed by another key, or with an unknown `schemaVersion`, is refused.
* The remote `build` is compared to the locally applied build numerically.
* Every file is decided on its own, by hash. Downloads go to `<path>.part` with Range resume,
  timeouts and retries, and are only committed with `File.Replace` after the SHA-256 matches.
* Only paths the launcher itself installed are ever deleted — never player content, never
  base-client files. Every manifest-supplied path is validated and re-checked for root containment.
* The launcher refuses to run while the game is running (single-instance mutex) and needs no
  administrator rights; install under a user-writable path such as `C:\Games\SWGEmuRenegades`.

## Layout: two programs, one format

This folder is the program **players** run: it fetches patch data and keeps the install current. The
program that **creates** that patch data is the sibling folder `../RenegadesPatcher` (its own README
has the runbook). They are siblings, not nested, and the patcher's csproj references
`src/Renegades.Patching` across the folder boundary, so there is one definition of a manifest, one
validator, and one signer — not two that can drift apart.

```
RenegadesLauncher.slnx
  src/Renegades.Patching/      the update engine and the patch format. netstandard2.0 + net48.
                               No UI references, which is what makes it testable.
  src/Renegades.Launcher/      THE EXE PLAYERS RUN (net48 WinForms): Program.cs, LauncherForm.cs,
                               Feed.cs (the feed address and the embedded public key live here),
                               app.manifest, keys/manifest.public.json.
  tests/Renegades.Patching.Tests/   the test suite, including end-to-end runs against a real
                               HttpListener bucket over real sockets.
```

## Build and run

```bash
dotnet build   RenegadesLauncher.slnx
dotnet test    RenegadesLauncher.slnx
dotnet publish src/Renegades.Launcher -c Release
```

`publish` writes a folder, not one file: the exe, its config, and the dependency dlls under `RGDLLS/`.
.NET Framework 4.8 on Windows 7 has no single-file bundler that can extract itself, so this is the
shipped shape:

```
RenegadesLauncher.exe
RenegadesLauncher.exe.config     must stay beside the exe: binding redirects and the
                                 loadFromRemoteSources switch live here
RGDLLS/                          all dependency dlls, loaded via an AssemblyResolve hook
```

Put that folder **inside the game folder** — the launcher patches the folder its own `.exe` sits in.

A release zip that a player downloads and unzips by hand arrives with Windows' "this came from another
computer" mark on every file inside it, and .NET will not `LoadFrom` a marked dll: without
`loadFromRemoteSources` in that `.config`, the launcher dies before its window opens, with
`FileLoadException 0x80131515`. A player already stuck on a marked folder clears the mark by
right-clicking the zip, choosing Properties, ticking **Unblock**, and extracting again (or by extracting
over a copy that is already on their own disk).

Anything that touches patch data — `keygen`, `import-cfg`, `scan`, `validate`, `render-cfg`,
`verify-install`, `publish` — is run from `../RenegadesPatcher`, where the content and the signing
key live. `patchtool verify-install <gameDir>` is the support tool worth keeping in mind: it hashes
a real install against the manifest, which is how you answer a player whose client "isn't updating".

## Using this for your own server / patch feed

Everything the launcher needs comes from one `manifest.json` at a URL you choose, so you can run
your own feed with your own content. The steps, in order:

1. **Get both folders.** The launcher (`RenegadesLauncher`) and the patcher (`RenegadesPatcher`)
   share one manifest format, one validator, and one signer, so keep them as siblings and copy both
   to your machine.
2. **Generate your own signing key pair** with `patchtool keygen`. Keep the private key only on your
   publish machine (it is gitignored). Replace the public key the launcher embeds — put yours in
   `src/Renegades.Launcher/keys/manifest.public.json`; the build embeds it in the exe, so the
   launcher will only accept manifests signed by your key.
3. **Point the launcher at your feed.** Edit `BaseUrl` in `src/Renegades.Launcher/Feed.cs` to your
   HTTPS URL, and set `baseUrl` in the patcher's `patchtool.config.json` to the same value — a test
   fails the build if the two drift apart. Note that `BaseUrl` is a compiled-in constant: pick the
   hostname you will keep *before* you hand the launcher to anyone, because changing it later means
   shipping every player a new build.
4. **Host the manifest on any static HTTPS host.** The launcher fetches `manifest.json` and, beside
   it under that exact name, `manifest.sig`. Upload every file your manifest names to the same host
   (the manifest's own URLs decide where each one is fetched from). No special server software is
   required — the manifest is the only contract.
5. **Publish your content** with the patcher's `scan` / `validate` / `publish` flow, then rebuild and
   re-publish the launcher exe from step 3.

The manifest schema, the validation rules, and the signature format are all defined in
`src/Renegades.Patching` and exercised by the test suite — read those if you want to hand-craft a
manifest instead of using `patchtool`.

## Security rules this project keeps

* We distribute only content we made. `RenegadesPatcher`'s `scan` refuses base-client files by name
  using the mount lines in the cfg template; `PatchPlanner` blocks those same paths in both
  directions, so even a forged manifest cannot make a launcher overwrite or delete one.
* The manifest signing private key is never committed (`keys/` and `*.private.json` are gitignored
  in both folders). The public key is committed in `src/Renegades.Launcher/keys/` and embedded in
  the launcher, because a key read from the game folder could be swapped alongside a forged
  manifest.
* A manifest with no files in it (the initial patch, which carries only the server address and the
  cfg template) is applied at launch with no confirmation dialog, because there is nothing to
  download or delete; the dialog stays for anything that fetches or removes.

## License

Released under the Unlicense — see [LICENSE](LICENSE).
