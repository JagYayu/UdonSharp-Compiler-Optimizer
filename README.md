# UdonSharp Compiler Optimizer

The stock UdonSharp compiler rebuilds every U# program after a one-line change. This patch adds incremental compilation and speeds up full compiles for VRChat Worlds 3.10.6.

The patch replaces seven editor-only .cs files under Packages/com.vrchat.worlds/Integrations/UdonSharp. Generated Udon programs and runtime behaviour are unchanged. The same changes are available as a git patch.

- Target: com.vrchat.worlds 3.10.6 (Unity 2022.3.x)
- Replaces: 7 files, one of them new
- Patch: [patch/udonsharp-compile-opt.patch](patch/udonsharp-compile-opt.patch)
- Chinese: [README_ZnCn.md](README_ZnCn.md)

## Results

These numbers come from a large U# world. Your times will depend on the project and the machine.

| Scenario | Before | With this patch |
|---|---|---|
| Full compile (53 programs) | 1–4.3 min | 26–29 s |
| Edit a small U# script | full recompile (1 min+) | 4–6 s |
| Edit a source file used by the largest program | full recompile | about 26 s |
| Emit the largest program | 59.5 s | 11.5 s |
| Assemble the largest program's UASM | 8.5 s | 5.4 s |

Version 1.1 adds an assembly cache, moves the incremental filter before Roslyn Emit, and invalidates subclasses when a base class changes. On a larger project:

- a compile with no changes returns after filtering in 0.6–1.6 s (8.1 s before)
- a method-only edit compiles one program in 7.7 s (14.4 s before); the log shows "Roslyn Emit: skipped (cached assembly)"
- changing a field default still emits from scratch (17.2 s)
- a full compile takes 39.2 s
- U# Bind is now the slowest phase, at about 6.5 s
- editing a base class invalidates all of its U# subclasses (filter test: 5/64 selected), instead of relying only on UASM dependency comments

The 53 .uasm files from that test matched the pre-patch output byte for byte (SHA-256). A few programs can emit methods in a different order after a domain reload; that is existing U# nondeterminism and also happens with the stock compiler.

## Why stock U# is slow

Most of the time is spent in the compiler, not in the generated program.

1. ValueTable copies its parent name set and ID map for every block scope. Large generated behaviours create thousands of scopes.
2. DirtyAllValues walks the whole parent chain on every call, condition and short-circuit expression.
3. GetConstantValue scans the global table linearly.
4. UASM is assembled from text. A very large program means a very large StringBuilder and a long parse in the closed-source assembler.
5. The largest program is emitted and assembled as one unit, so it cannot use the other EmitAllPrograms workers.

## Repository layout

| Path | Purpose |
|---|---|
| dist/Packages/... | the seven patched .cs files (modified SDK sources; see NOTICE) |
| patch/udonsharp-compile-opt.patch | the same change as a git patch |
| scripts/install.ps1 | install and revert helper |
| README.md / README_ZnCn.md | English and Chinese docs |
| CHANGELOG.md, NOTICE.md, LICENSE | changelog, third-party notice, license |

## Files

Overwrite these files under Packages/com.vrchat.worlds/Integrations/UdonSharp/.

| File | Change |
|---|---|
| Editor/Compiler/Emit/ValueTable.cs | Parent-chain lookups instead of per-scope copies; a dirtyable-values list; memoized constant lookup |
| Editor/Compiler/Assembly/AssemblyModule.cs | Preallocated StringBuilder in BuildUasmStr |
| Editor/Compiler/UdonSharpIncrementalCache.cs | New file: incremental cache, dependency invalidation, and the reusable Roslyn assembly cache |
| Editor/Compiler/UdonSharpCompilerV1.cs | Runs the filter before Roslyn Emit, binds and emits only the selected programs, and reuses the cached assembly when field signatures match; TickCompile skips untouched programs; ProbeEnabled switch |
| Editor/Compiler/CompilationContext.cs | Adds incrementalSkipped, hasSerializedProgram, SourceFingerprints, IncrementalPrograms, IncrementalSkippedCount |
| Editor/UdonSharpProgramAsset.cs | Forwards forceCompile and the settings toggle to the compiler (IncrementalForceFullRecompile) |
| Editor/Editors/UdonSharpSettings.cs | Adds the incremental toggle and the cache-clearing button to Project Settings > Udon Sharp > Compiler |

## Installation

1. Close Unity first.
2. Back up the current package folder, or commit it if the project is a git repo.
3. Install using one of these options.

Option A, script:

~~~powershell
powershell -ExecutionPolicy Bypass -File ./scripts/install.ps1 -Project "D:/Path/To/YourUnityProject"
~~~

The script checks that com.vrchat.worlds is 3.10.6, copies the seven original files to .backup/<timestamp>/, then installs the patched files. It also refreshes their timestamps so Unity reimports the compiler instead of keeping a stale UdonSharp.Editor.dll.

Option B, git patch:

~~~bash
cd /path/to/YourUnityProject
git apply --check /path/to/repo/patch/udonsharp-compile-opt.patch
git apply /path/to/repo/patch/udonsharp-compile-opt.patch
git add -f Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/Compiler/UdonSharpIncrementalCache.cs
~~~

Option C, manual copy: copy dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/** over the same paths in your project.

4. Open Unity and let the scripts recompile. One domain reload is expected.
5. Open Project Settings > Udon Sharp > Compiler and check that "Incremental compile (U# Optimizer)" is present and enabled. The same section has the Clear U# Optimizer cache button.

The first compile after installation is a full compile. It builds the fingerprint cache and the assembly cache; incremental behaviour starts afterwards. An existing version 5 cache is migrated automatically. A version 4 cache is discarded and rebuilt once. If the assembly cache is missing, the next compile that needs it emits normally and fills it.

If Unity reports error CS, check that com.vrchat.worlds is exactly 3.10.6. Do not force this patch onto a different SDK version; rebuild it from that version's sources instead.

## Usage

### Incremental compile

Project Settings > Udon Sharp > Compiler > Incremental compile (U# Optimizer)

- On (default): only programs whose own files or dependencies changed are rebuilt. The rest keep their existing program assets.
- Off: every compile rebuilds all programs, like the stock compiler. This is useful for troubleshooting.

Force Compile, switching build targets, and CompileAllCsPrograms(forceCompile: true, ...) still bypass the incremental path.

### Checking that it works

The Console gains lines like:

~~~text
[U# Optimizer] incremental: compiling 1/53 programs, 52 unchanged skipped
[U# Optimizer] incremental: 52 unchanged programs reused from cache
[UdonSharp] Compile of 1 script finished in 00:05.632
~~~

A full compile still logs a single "Compile of 53 scripts finished" line. With probes enabled, a method-only edit that reuses the assembly cache also prints "[U# PROBE] Roslyn Emit: skipped (cached assembly)".

### Clearing the cache

Use Project Settings > Udon Sharp > Compiler > Clear U# Optimizer cache. It deletes these files under Library/UdonSharpCache/:

- UdonSharpIncrementalCache.json
- UdonSharpIncrementalAssembly.dll
- UdonSharpIncrementalAssembly.json

It also resets the in-memory cache. The next compile is a full compile; existing program assets are not affected. You can delete the files manually if you prefer.

### Phase timings

Set UdonSharpIncrementalCache.ProbeEnabled to true at the top of Editor/Compiler/UdonSharpIncrementalCache.cs. The Console then prints [U# PROBE] timings for setup, Roslyn Emit, Bind, Emit + Assembly, per-program emit, and UASM sub-steps. Leave it off for normal work; the probes add overhead.

## Uninstall

1. Close Unity.
2. Restore your backup, or reinstall com.vrchat.worlds 3.10.6 from VRChat Creator Companion or the official SDK.
3. Optionally delete the three cache files listed above.
4. Reopen Unity. The settings toggle disappears with the patch.

If the project is a git repo and the patch is the only change, git apply -R patch/udonsharp-compile-opt.patch reverses it. If you installed with the script, run install.ps1 -Project <path> -Revert. It restores the originals from .backup/<timestamp>/ and removes the added cache file.

## Known limitations

- Upgrading the VRChat SDK overwrites these files. Re-apply the patch after an upgrade, and only onto sources that still match 3.10.6.
- Packages/.gitignore contains com.vrchat.*/, which ignores the whole package directory. The new UdonSharpIncrementalCache.cs will not show up in git status; use git add -f once before committing.
- Peak memory can still be high on very large worlds. The text assembler and the instruction objects are the main cost; avoiding them would require building IUdonProgram directly.
- Editing a source file used by the largest program still takes about 26 s. That program is emitted and assembled as one unit. Splitting it would help, but it changes behaviour boundaries.
- Dependency tracking is heuristic, based on the previous UASM. Deleted files, a missing cache, or missing program assets fall back to a full compile. If you suspect a missed rebuild, use Force Compile or turn the toggle off temporarily.
- Debug info cannot be disabled with the Roslyn version bundled with U#.

## License

This is an unofficial project and is not affiliated with or endorsed by VRChat Inc.

The seven files under dist/ are modified copies of VRChat SDK - Worlds 3.10.6, © VRChat Inc., and remain under the VRChat SDK License. See NOTICE.md.

The new cache file, the U#_OPT changes, the install script and these docs are released under the WTFPL. See LICENSE.

Use at your own risk. If you are a rights holder and want a file removed, open an issue and it will be taken down.

## How it works

- Entry point: UdonSharpProgramAsset.CompileAllCsPrograms(bool forceCompile, bool editorBuild) calls UdonSharpCompilerV1.Compile(options).
- Phases: setup, Roslyn compile, root discovery and filtering, Roslyn Emit (or cached assembly), Bind, Emit + Udon Assembly, then ApplyProgram / Rehash / Scene Fixup on the main thread.
- The filter runs before Roslyn Emit. If no roots remain, the compile returns without emitting. BuildUdonBehaviourInheritanceLookup still uses the full root set.
- The main cache is { version: 5, files: [{ path, hash }], programs: [{ path, deps }] } at Library/UdonSharpCache/UdonSharpIncrementalCache.json.
- The assembly cache is UdonSharpIncrementalAssembly.dll plus UdonSharpIncrementalAssembly.json (version 1) in the same directory. The JSON stores a field signature for each type: type/base chain, field name, field type, attributes, and constant or default initializer. The assembly is reused only when every root has a matching signature and no explicit constructor. Otherwise the compiler emits normally and overwrites the cache.

## Version

- Current version: 1.1
- Baseline: com.vrchat.worlds 3.10.6 (Unity 2022.3.22f1)
- Files: 7 (1 new)
- Patch size: about 58 KB (59,151 bytes)
