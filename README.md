# Flashpoint

An experimental Windows launcher for the Steam release of tModLoader **2026.10.3.1**. Flashpoint builds a separate client from your installed files. On first launch it prepares each distinct engine method once and starts compiling mod methods while it discovers later ones.

Flashpoint saves **compilation plans, not native code**, under `Client/JitPlans`. It uses previous batch timings to start slow work earlier. The loader still applies the current mod filters and checks all selected methods on each launch so mods can unload and reload normally. Small selections (under 256 methods) do not use plans. To reset the timings, close the client and delete only `Client/JitPlans`.

1. Install Terraria and the matching tModLoader release through Steam. Install PowerShell 7.3 or newer and an x64 .NET SDK (7.0.100 or newer).
2. From the repository folder, run `pwsh -NoProfile -File .\Build.ps1`. For a different Steam library, add `-SteamPath 'D:\SteamLibrary\steamapps\common\tModLoader'`. The build checks the release and compares method selection with the original loader.
3. Keep Steam open and run `Flashpoint.bat`. With no arguments, the launcher selects `-profile Fargo -fixed`. Use `Flashpoint.bat -profile Fargo` for normal profile mode. The client uses your local mods, characters and worlds. Back up saves first. Do not run both clients at once. Remove any Steam launch override to return to the original tModLoader.

After updating the local pack, close tModLoader and start Flashpoint as usual. For fixed profiles the launcher checks the installed archive hashes and the prepared client version. A newer Fargo `TmlSync/revision.txt` also selects the updater's local `Mods/enabled.json`. Forge rebuilds changed images and affected dependencies before starting the game. If preparation fails, the launcher shows the reason and starts the same profile in normal mode, which loads slower. The next start tries the preparation again. The launcher does not run the server updater or connect to a server. Only use trusted local mod archives.

## Faster repeat launches

Flashpoint overlaps local archive indexing with graphics startup. It saves per-mod metadata and up to 256 MiB of decompressed startup textures in `Client/StartupCache`. Texture data follows the ordered pack. Metadata follows each mod and its dependencies. Close Flashpoint and delete `Client/StartupCache` to rebuild it. The cache stays local and does not replace server checks.

For **warm standby**, run `Flashpoint.bat -profile MyServer -standby`. Save and exit the world normally, then minimize the game at the main menu. Repeat the same command to resume. The launcher checks the profile, mode, arguments, local archive names, sizes and timestamps, and profile settings. If the minimized client cannot confirm a match, the launcher starts a new process. A direct join is never redirected. Restoring the window manually does not check for updates. Standby retains the client in memory and does not keep a connection open. Quit before updating the pack or switching profiles.

## Offline pack preparation

After saving a server profile, close the game and run `pwsh -NoProfile -File .\Forge.ps1 -Profile MyServer`. Forge reads the enabled list and requires trusted local `.tmod` files named after the mods. Use `-Mods 'D:\MyMods'` for an alternate folder. This tool loads assemblies from the pack. Use it only with mods you trust. It does not download updates or change the original archives.

Forge prepares assembly manifests, ordered registration and JIT candidates, asset indexes, supported hook edits and binary language tables. Changes invalidate the affected mod and its dependency consumers. In fixed mode, missing or damaged index files fall back to normal discovery. Live mod filters, server checks and dynamic callbacks still run. Detailed callback timings and method selection comparisons run only with `-auditload`.

## Optional fixed pack

Close the game and run `pwsh -NoProfile -File .\Forge.ps1 -Profile MyServer -Fixed`. The first build downloads the pinned Windows x64 Crossgen2 tool from NuGet into the private client folder. Alternatively supply `-Crossgen2 'D:\Tools\crossgen2.exe'`. Only prepare mods you trust.

Launch with `Flashpoint.bat -profile MyServer -fixed`. This loads the prepared mod images in non-collectible contexts. The original mods remain installed and the server still validates them. Restart instead of reloading; use normal mode without `-fixed` to sync a changed server. The images under `Client/FixedPacks` are local executable files. Do not share them or use someone else's cache.

When every enabled local archive matches a fixed manifest, Flashpoint uses that list for startup and leaves Workshop subscription notices for the next standard launch. Changes to the list, missing files and modpack overrides keep normal discovery. Trust, dependency, archive and multiplayer checks still run. Forge reuses verified native images only when the compiler, engine and mod dependency closure match.

`pwsh -NoProfile -File .\Update-Pack.ps1 -Profile MyServer -UpdaterUri $url` manually runs the reviewed signed-pack updater and rebuilds the selected fixed profile. This updates the normal mod folder and enabled list. Close the game first. The command keeps a `FlashpointBackup-*` directory beside `Mods`. An explicit `-Exclude ModName` omits an optional incompatible mod from both enabled lists without removing its archive. A changed updater script requires review before use. Do not publish your URL or backup.

Both modes learn which texture, audio, shader and font requests block loading. On the next load of the same ordered pack, Flashpoint gives priority to the longest waits across all mods. The budget depends on available memory and cannot exceed 256 MiB. Custom readers and sources retain control of their own requests. Removing `Client/StartupCache` resets the predictions.

Fixed packs keep a local data snapshot in `Client/StartupCache/warm.bin`. It contains reusable data, not process memory. A new launch checks each section against its mod or pack identity. Forge links supported Calamity edits and compiles constant-only entity defaults. The runtime keeps gameplay callbacks, item instances and server validation live. Compatible flight UI and boss textures load on demand, with advance requests at world entry and boss spawn. Use `-auditload` to compare restored defaults and geometry to the normal callbacks. No service or automatic prelaunch is installed.

Normal launches also use Forge registration order when the live type list matches. Otherwise, Flashpoint prepares the order from the current types. It uses counts from the last successful load of the same pack to reserve space for content and name lookups. JIT workers give priority to upcoming constructors and adjust concurrency during large mods. Constructors, filters and registration callbacks still run in order.

Flashpoint automatically generates factories for assemblies with at least 32 eligible public constructors. Fixed mode uses the verified local factories from Forge. Use `-generatedregistration` to include smaller assemblies. Other content still uses the normal constructor path.

The `Asset prediction` log shows missed requests and their wait time. `Asset timings` separates texture reading and decompression from queued time and main-thread upload work. These are summed CPU timings, not GPU execution times. Texture cache writes continue after mod loading. A cancelled or failed write leaves the previous cache in place. Close the game normally before copying or removing the cache.

Fixed mode ranks requests by previous waits, repeat use and estimated decoded size. Standard Luminance effects can start before array resizing. Optional first-world recolors load during recipe setup. `World graphics ready` reports completion. `World graphics entry wait` reports any remaining wait before a connection or world entry. `First main menu draw` is a separate marker from tModLoader's `Mod Load Completed`. Do not add the duration of work that ran concurrently.

Fixed mode reads generated constructor, initialization and recipe tables during graphics startup. It binds them only after validating the pack and checking live dependencies. The vanilla recipe runner keeps live item defaults and recipe registration in order. It uses the original setup method if that method has a detour. The faster recipe transfer path applies only to private refresh streams, not multiplayer packets.

`Native IL state` means the live edits matched a compiled method, including its branches and operands. Other chains still use runtime compilation. The `Tempest` log separates unchanged probes from prepared edits. `Music` counts reuse of read-only Vorbis tables across identical setup packets. Playback, stream ownership and loop points are still separate for every track.

Forge identifies uninterrupted subscriptions to the same IL event. Flashpoint publishes each eligible group as one transaction, including when other mods already edit the method. Hooks keep their individual removal handles. In fixed mode the mixed-chain compiler runs after the live edits. Unsupported bodies use MonoMod. See `Hook transactions` in the client log for counts.

Fixed mode remembers up to 256 numeric texture slots requested at world entry. It prepares those textures during the next launch of the same pack. During the first 120 world draws, the fixed-step loop can draw after four catch-up updates and keeps the unconsumed time for the next tick. This does not set a frame limit. `-frameprofile` also reports the peak number of updates between draws.

## Registration and entity diagnostics

For a changed fixed pack, run the native build and Forge before comparing load times. Keep `TempestVariants.ps1` beside `Build.ps1`. The first load records which mod methods other mods hook. Later loads prepare originals only when the same module and method are approved by the live JIT filter. `Mod hook inputs` reports the number reused. This cache contains identifiers, not executable code.

Calamity, Tempest, Subworld Library, Fargo and Noxus can use native versions of supported hook combinations. Flashpoint checks the actual edited method before it selects a version. It still reads current world settings and invokes the live callbacks. Changes to the IL, mod version, reader or data can select the original path. In particular, `-auditload` intentionally performs the original Noxus constellation readback for comparison; do not use that timing as a normal launch measurement.

Fixed mode binds eligible `On_` hooks to typed adapters and recognized IL chains to native variants. MonoMod still owns ordering and removal. Each installation binds its own live delegate cells. Configured hooks and occupied slots retain the original dispatch path. `Registration hooks` reports inclusive installation time for registration only. Do not add it to the enclosing `ModContent.LoadModContent` time.

Forge emits constructor blocks that require a matching live sequence. The loader checks each type's eligibility and uses ordinary dispatch for custom autoloaders and late hooks. `Compiled registration dispatches` counts ordered operations and completed blocks. Rebuild with `-Crossgen2 auto`, then run Forge with `-Fixed` to use the new images.

The first load learns preparation deadlines. Repeat launches prioritize immutable language and resource tables, hook bodies and compressed reads by when the pack first needed them. `Registration preparation` shows aggregate worker time and the delay to drain the queue.

Use `-auditload` to write a private `Client/initialization.local.log` with the top 100 instrumented initialization calls by exclusive wall time. The report separates nested calls, blocking asset waits, hook work and measured probe time. Do not add inclusive times or overlapping threads. Audits also run original callbacks for comparison, so use a normal launch for elapsed time. `-frameprofile` logs the first 120 in-world draw intervals without changing frame limits.

In fixed mode, `-auditload` also records registration in `Client/StartupCache/registration` and replays it into a separate registry. It checks live type identity, owners, numeric IDs and entity links; it never replaces the live registry or skips unknown callbacks. It also compares static applicability masks and prepared audio with the original calculations. Normal launches skip this diagnostic registry. Mutable predicates run live. Rebuild fixed packs after upgrading Flashpoint. Keep the generated `.factories`, audio cache and all diagnostic files private.

## Optional engine precompilation

Use `pwsh -NoProfile -File .\Build.ps1 -Crossgen2 auto` to precompile the patched engine, Flashpoint helper, FNA, ReLogic, Cecil and MonoMod libraries. This uses the same pinned Windows x64 Crossgen2 8.0.23 compiler as Forge. The older 8.0.0 compiler can skip large methods that reference FNA types. You can still supply a local executable path instead of `auto`. Run the normal build again to return to managed images.

After a client rebuild, the fixed launcher runs Forge on the next launch. You can also run Forge manually with `-Fixed`. Forge prepares native factory images, supported initialization methods, static recipe declarations and discovery indexes. Fixed launches check the warm data file before reading its mapped sections. The loader still resolves current IDs, runs dynamic callbacks and handles unsupported methods normally.

`-auditload` writes content types, IDs where exposed and callback stages to `Client/registration.local.log`. Keep this file private. Do not add concurrent JIT time to registration.

## Multiplayer profiles

Start `Flashpoint.bat -profile MyServer` before joining. Use a different short alias for each server, not its address or password. The first run copies your enabled list and mod settings into `Client/Profiles/server-MyServer`. Join normally and accept any required changes. After you enter the world, Flashpoint remembers the loaded versions, hashes, dependencies and server configurations locally.

Use the same command for subsequent launches. The client selects the profile before loading mods. The real server still checks your mods and settings. Changes or unavailable versions can still require a download or reload. If the endpoint changes, use a new alias. Launch without `-profile` for single-player or your original settings. Profiles do not copy or replace characters or worlds. Installed mods and downloads are shared with the normal client.

## Verification
The build compares stock, empty-cache and cached launches in separate processes using a temporary folder. Add `-TestMod 'path\to\mod.tmod'` to measure a trusted standalone mod with no missing dependencies. These are isolated method preparation times, not full game startup times.

Do not upload the `Client` folder, mods, saves, crash dumps or unredacted logs. For performance reports, share the `JITModsAsync`, `Mod Load Completed` and `[Flashpoint]` timings from `Client/tModLoader-Logs/client.log` only.

---
# tModLoader, a Terraria modding API [![Build Status](https://travis-ci.org/tModLoader/tModLoader.svg?branch=master)](https://travis-ci.org/tModLoader/tModLoader) [![Discord](https://img.shields.io/discord/103110554649894912.svg?style=flat-square)](https://tmodloader.net/discord)

tModLoader (TML) is an open-source, community-driven, modification and expansion of the Terraria game that makes it possible to make and play mods. TML expands your Terraria adventures with new content to explore created by the Terraria community! TML allows players to create and play Terraria mods and is designed in such a way so that you can play alone or together with friends, with one mod or with multiple mods: choose to play however you like! It is however required that all your friends also install TML if you want to play together; vanilla users can't play with TML users. Find the instructions below to learn how to install TML.

**Note**: the code on this GitHub repository will be ahead of the current released version.

<p align="center" >
<img src="http://i.imgur.com/kdcROYP.png"/>
</p>

## Instructions

Want to play or create mods? Or do you want to contribute to tModLoader perhaps?
Click the text that applies to you.

### [Get tModLoader on Steam](https://store.steampowered.com/app/1281930/tModLoader/)

### [I am a **player**](https://github.com/tModLoader/tModLoader/wiki/tModLoader-guide-for-players) (Play mods)

### [I am a **developer**](https://github.com/tModLoader/tModLoader/wiki/tModLoader-guide-for-developers) (Create mods)

### [I am a **contributor**](https://github.com/tModLoader/tModLoader/wiki/tModLoader-guide-for-contributors) (Help create tModLoader)

## Support us

First and foremost, TML is largely a community endeavor: built by the community; used by the community. Without all the contributions people in the community have made over the years, TML would not be in the state it is in. TML is a free-to-use modification of the game and will stay that way. However, if you would like to buy us a coffee, or maybe even multiple, you can choose to pledge some money to support us financially. We'd like to kindly express once again that TML was not created to create a profit. All of the core team members continue their best efforts to improve and maintain TML despite their real-life obligations, free of charge or any request from the community.

The preferred method of supporting the core team is by [choosing a pledge through Patreon](https://www.patreon.com/tmodloader). All of the money donated this way is equally shared amongst the core members to those who wish to receive part of it. This truly is the right way to support us financially if you want to do so. By becoming a patron you can receive a special role on our Discord server if desired. You should be able to couple your Discord account to your Patreon account and automatically receive your role.

If you do not want to use a Patreon subscription, you should contact one of the core team members through the Discord server to find an appropriate method of supporting us. Thanks again!

## Get in touch

If you would like to contact us or TML users, it's best to join our [Discord server](https://discord.gg/tmodloader). To use Discord you will need to register a new account on [their website](https://discordapp.com/).

## Contributors
### Core team
TML is largely created and maintained by a core team of contributors: **Blushiemagic**, **Chicken-Bones**, **Jopojelly**, **Jofairden**, **Mirsario** and **Solxanich**

This project exists in its current state thanks to all the people who have contributed:

<a href="https://github.com/tModLoader/tModLoader/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=tModLoader/tModLoader&max=900&columns=20" />
</a>

## License
TML is licensed under the [MIT license](https://github.com/tModLoader/tModLoader/blob/master/LICENSE)
