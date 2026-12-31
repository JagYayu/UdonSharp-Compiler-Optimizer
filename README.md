# UdonSharp Compiler Optimizer

An unofficial editor patch for **VRChat Worlds 3.10.6 / Unity 2022.3.22f1**. It changes seven SDK C# sources and adds one under `Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor`. It includes faster full-build data structures and limited incremental editor compilation.

[简体中文](README_ZnCn.md) · [Changelog](CHANGELOG.md) · [Offline regression tests](tests/README.md) · [Third-party notice](NOTICE.md)

**v1.2 · 2026-12-31.** Compared with v1.1, the distribution also patches `Compiler/Emit/Value.cs`. Use the exact Worlds SDK listed above. SDK updates can replace installed files. Other SDK versions and Unity 6 have not been verified.

## What gets rebuilt

| Editor input | Programs regenerated |
|---|---|
| Unchanged inputs and recognized program assets | None. The compiler returns before Roslyn Emit |
| Self-contained instance method on an isolated, sealed, direct subclass of `UdonSharpBehaviour` | That program only, including binding |
| Eligible instance method body or literal `int` field default in a custom inheritance hierarchy | The declaring program, if any, and all its descendants |
| Eligible private void callback or literal `int` field default on a sealed direct subclass | Its owner |
| Supported static helper body or integer constant | Programs using the changed symbol, including transitive callers and field initializers |
| New or removed non-public entry required by another script | Also regenerate every program whose reference export set changed |
| First use of cache format 9, unusable snapshot, changed target, defines, compiler, references, debug settings or program identity | All programs |
| File additions or removals, multiple edited files, signature changes or uncertain analysis | All programs |
| Client compilation, return to editor, explicit force or incremental compilation disabled | All programs |

### Inherited methods

After an eligible inheritance edit the compiler binds **all programs** before generating Udon code. For each program it compares the non-public methods required by cross-script references, including methods declared on base types. A change in a sibling can therefore update an otherwise unchanged program. The log's compile count describes programs regenerated. It does not measure the number bound.

For example, if three programs derive from one abstract base, editing one leaf method can regenerate one program. Editing a method on the base selects all three. Removing the last call to a protected method also refreshes siblings that must lose that entry. If export verification fails, all programs rebuild and the snapshot is discarded.

The declaration outline must remain stable. Ordinary methods in partial classes are eligible. Split partial methods, generic methods and directives inside the changed body are outside the inheritance optimization. A line count change is allowed in the trailing instance members of a single class. Edits that could shift copied helpers or other types use the full path.

Client and editor builds write the same program assets. Each client compile invalidates the editor snapshot. All paths use the same compile policy, including direct SDK calls. When the SDK's own upload compilation is disabled, no compiler patch can force a skipped callback to execute. Keep upload compilation enabled.

The old persisted DLL optimization is disabled. Every nonempty selection uses fresh Roslyn output for initial values and diagnostics. This trades some v1.1 speed for correct field values and dependency handling. Previous UASM comments no longer decide whether to rebuild.

## Install and uninstall

The release includes eight ready-to-copy files under `dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/`. Installation overwrites seven SDK sources and adds `Compiler/UdonSharpIncrementalCache.cs`. Runtime scripts and scenes are outside the installer’s file list. Choose one of the following methods and use its matching uninstall procedure.

### PowerShell installer

Close Unity first. Preserve your own project backup. Start with stock SDK files or the exact v1.1 files. Run the Windows PowerShell commands below from the root of a writable distribution copy. Keep the same distribution folder and project path for verification and undo.

~~~powershell
$project = 'D:/Path/To/YourUnityProject'
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -WhatIf
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -Verify
~~~

The installer checks the package name, version, pinned payload and existing file hashes before writing. Mixed or modified files, legacy DshIncremental scripts and other SDK versions are refused. There is no force override. Review local changes separately. Keep `scripts/payload.json`, `dist/` and `.backup/projects/` together.

Backups are scoped to the project path and include a verified manifest. Installing twice preserves the first snapshot. Existing metadata is preserved. If needed the installer creates a .meta for the new script. Reverting verifies the installed files and backup and restores the managed sources and cache script metadata to their pre-install state. An upgrade from v1.1 reverts to v1.1. The installer leaves generated programs and Library caches alone.

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project $project -Revert
~~~

After an interrupted operation, close Unity and retry `-Revert` from the original distribution after resolving locks. If the script detects changed contents, do not delete files or substitute another project's backup. Preserve local edits first. There is no automatic fallback to timestamped v1.1 backups. For a clean SDK use a verified stock copy. After changing or reverting compiler versions clear old optimizer caches and perform a full compile.

### Git patch

The [plain patch](patch/udonsharp-compile-opt.patch) is an alternative for stock Worlds 3.10.6. Close Unity and back up the project. Set the same `$project` as above. From the distribution root, check the patch first. Run the second command only if the check succeeds.

~~~powershell
$patch = (Resolve-Path -LiteralPath './patch/udonsharp-compile-opt.patch').Path
git -C $project -c core.autocrlf=false apply --check --whitespace=error $patch
if ($LASTEXITCODE -eq 0) { git -C $project -c core.autocrlf=false apply $patch }
~~~

For reversal, run `git -C $project -c core.autocrlf=false apply -R --check $patch` and repeat without `--check` only on success. Git can report original SDK whitespace during reversal. This route does not manage backups or Unity-generated metadata. Keep the two installation methods separate. See [NOTICE](NOTICE.md) before use or redistribution.

### Manual copy

Close Unity. Start with stock Worlds 3.10.6 and back up the package outside the project. Copy the contents of `dist/Packages/` into the project’s `Packages/` directory, merging matching subdirectories. Keep existing `.meta` files. To uninstall, close Unity and restore the original sources from that backup. Remove the extra cache script and its generated `.meta` only if both were absent before installation. Manual copies have no installer snapshot.

After installation, reopen the project, let Unity import the compiler and run a full U# compile. After uninstalling, recompile with the restored compiler.

## Editor settings

Open **Project Settings → Udon Sharp → Compiler**. Incremental compile is enabled by default. Disable it or explicitly request `UdonSharp.UdonSharpProgramAsset.CompileAllCsPrograms(forceCompile: true)` for a full build. The `Clear U# Optimizer cache` button removes the format 9 snapshot in `Library/UdonSharpCache/UdonSharpIncrementalCache.json`, temporary file and older optimizer caches. It does not remove program assets. The next compilation starts cold.

An editor snapshot is published after successful application and scene fixup. A build interrupted after invalidation will rebuild. Logs report reused programs. Keep `ProbeEnabled` false outside profiling.

## Performance and limitations

The full-build patch tracks copy-on-write references as they open and flushes them in allocation order. It uses a direct lookup for immutable primitive constants and strings, and shares one ordered value list between assembly generation and heap sizing. U# binding, a large individual program and the text assembler can still dominate. Timings in the [archived changelogs](changelogs/) are specific to earlier versions and workloads. No new speed or output-equivalence guarantee is made.

The offline tests use a reduced host. Isolated checks cover Windows editor and client-mode U# compilation. Complete world builds, live gameplay, Android, headset debugging and interactive import behavior for v1.2 remain unverified. Use a test copy first. If a result looks stale, clear the optimizer cache, force a full compile and compare the output before uploading.

## License

Unofficial and unaffiliated with VRChat Inc. The SDK-derived sources remain subject to the applicable SDK license. See [LICENSE](LICENSE) and [NOTICE.md](NOTICE.md) for the distinction between SDK code and project contributions.
