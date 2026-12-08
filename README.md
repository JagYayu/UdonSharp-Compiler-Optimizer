# UdonSharp Compiler Optimizer

A drop-in replacement patch for the **VRChat UdonSharp (U#) compiler sources** that fixes the classic "every edit sits at *U# Compile 99%* for minutes" problem. Full compiles get **2–3× faster**, and a new **incremental compile** path recompiles only the programs affected by your change.

- Target: `com.vrchat.worlds` **3.10.6** (Unity 2022.3.x)
- What it is: **7 replacement .cs files** inside `Packages/com.vrchat.worlds/Integrations/UdonSharp` (editor-only code; runtime output is unchanged)
- Shipped also as a plain patch: [patch/udonsharp-compile-opt.patch](patch/udonsharp-compile-opt.patch) (`git apply` friendly)

[简体中文](README_ZnCn.md) | English

---

## Results

Test project: *Crypt of the Necrodancer VRChat Edition* — 53 U# programs, one of which (`NecroLevel`, generated from a 30,543-line source file) accounts for 920k Udon instructions and a 41 MB UASM.

| Scenario | Stock U# | With this patch |
|---|---|---|
| Full compile (53 programs) | 1–4.3 minutes (historical logs) | **26–29 s** |
| Edit a leaf script (e.g. `Skeleton1.cs`) | full recompile, ~1 min+ | **4–6 s** (`compiling 1/53`) |
| Edit `level.cs` (a dependency of NecroLevel) | full recompile | **≈26 s** (`compiling 2/53`, still dominated by NecroLevel) |
| Single-program emit (instrumented) | 59.5 s | **11.5 s** |
| Udon text assembly (41 MB, closed-source assembler) | 8.5 s | 5.4 s (only string building improved) |

**1.0.2 measurement (63-program project):** a no-change compile now returns after filtering in **0.6–1.6 s** (was 8.1 s); a method-only edit compiles `1/63` in **7.7 s** (was 14.4 s) and logs `Roslyn Emit: skipped (cached assembly)`. A field-default change still forces a fresh Roslyn emit (17.2 s), and U# Bind (~6.5 s) is now the dominant phase. Full compile: 39.2 s for 63 programs.

Correctness: all 53 `.uasm` outputs were compared byte-for-byte against the pre-patch baseline with SHA-256 — **53/53 identical** (opcode histograms and line counts match too). Method ordering differences for a handful of programs between domain reloads are pre-existing U# nondeterminism, present in stock U# as well.

---

## Why stock U# is slow

1. **`ValueTable` deep-copies its parent table for every block scope**
   `new HashSet<string>(ParentTable._nameCollisionCheckSet)` and `new Dictionary<>(ParentTable._uniqueIDTracker)` in the constructor / `LazyInitTable()`.
   Compiling NecroLevel creates 11,851 scope tables — **157 million string insertions** and 8.9 million dictionary copies (≈15 s CPU, plus heavy GC).
2. **`DirtyAllValues()` walks the whole parent chain** on every call / condition / short-circuit expression, materialising root's ~4.4k dirtyable values with `ToArray()` each time (root holds 79,822 values).
   Measured: 19,172 calls, **287 million visits, 24.5 s CPU**.
3. **`GetConstantValue` linearly scans** the global table: 92,135 lookups, **97.9 million comparisons, 5.3 s**.
4. **41 MB of uasm text** (`StringBuilder` without preallocation, repeatedly growing) and a closed-source `VRC.Udon.UAssembly.dll` that only accepts text — 4.6–8.8 s of parsing.
5. **One huge program cannot be parallelised**: `EmitAllPrograms` runs 12 threads, but the 41 MB program owns the whole Emit phase.

---


## Repository layout

| Path | Purpose |
|---|---|
| `dist/Packages/...` | the 7 patched .cs files (drop-in copy; modified SDK sources — see NOTICE) |
| `patch/udonsharp-compile-opt.patch` | the same change as a `git apply` patch (recommended for git projects) |
| `scripts/install.ps1` | one-command install / revert (backs up originals, checks the U# version) |
| `README.md` / `README_ZnCn.md` | English / Chinese docs |
| `CHANGELOG.md`, `NOTICE.md`, `LICENSE` | changelog, third-party notice, license |

---

## Files

Overwrite the same relative paths under `Packages/com.vrchat.worlds/Integrations/UdonSharp/`:

| File | Change |
|---|---|
| `Editor/Compiler/Emit/ValueTable.cs` | Name set / counter map are now resolved by **walking the parent chain** (no per-scope copies); new `_dirtyableValues` list so `DirtyAllValues` only visits dirtyable values; **memoised** constant lookup |
| `Editor/Compiler/Assembly/AssemblyModule.cs` | `BuildUasmStr`'s `StringBuilder` is **preallocated** (`_instructions.Count * 48 + 4096`) |
| `Editor/Compiler/UdonSharpIncrementalCache.cs` | **New**: incremental compile core (SHA-256 fingerprints, dependency-name invalidation, main cache at `Library/UdonSharpCache/UdonSharpIncrementalCache.json`) plus the reusable Roslyn assembly cache (`UdonSharpIncrementalAssembly.dll` + `.json`) |
| `Editor/Compiler/UdonSharpCompilerV1.cs` | Wires incremental compile in: filters **before** Roslyn Emit, only bind/emit programs that need it, and reuses the cached assembly for field-safe method-only edits; `TickCompile` skips untouched programs; probe switch `UdonSharpIncrementalCache.ProbeEnabled` |
| `Editor/Compiler/CompilationContext.cs` | Adds `incrementalSkipped`, `hasSerializedProgram`, `SourceFingerprints`, `IncrementalPrograms`, `IncrementalSkippedCount` |
| `Editor/UdonSharpProgramAsset.cs` | `CompileAllCsPrograms` forwards `forceCompile` and the settings toggle to the compiler (`IncrementalForceFullRecompile`) |
| `Editor/Editors/UdonSharpSettings.cs` | New **"Incremental compile (U# Optimizer)"** toggle and **"Clear U# Optimizer cache"** button in the settings panel; toggle on by default |

---

## Installation

1. **Close Unity** (so it cannot write the files back).
2. **Back up** (either way):
   - copy the whole `Packages/com.vrchat.worlds/Integrations/UdonSharp` folder, or
   - if the project is a git repo, commit the current state with `git add -f`.
3. **Install — pick one:**

   **Option A — script (recommended, no git required)**

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1 -Project "D:\Path\To\YourUnityProject"
   ```

   It checks that `com.vrchat.worlds` is 3.10.6, backs the seven original files up to `.backup\<timestamp>\`, then copies the patched ones in.

   **Option B — git patch**

   ```bash
   cd /path/to/YourUnityProject
   git apply --check /path/to/repo/patch/udonsharp-compile-opt.patch   # dry run
   git apply /path/to/repo/patch/udonsharp-compile-opt.patch
   git add -f Packages/com.vrchat.worlds/Integrations/UdonSharp/Editor/Compiler/UdonSharpIncrementalCache.cs
   ```

   **Option C — manual copy**

   Copy `dist/Packages/com.vrchat.worlds/Integrations/UdonSharp/**` over the same paths in your project.

4. Open Unity and let scripts recompile (one domain reload is expected).
5. Go to **Project Settings → Udon Sharp → Compiler** and confirm the new **"Incremental compile (U# Optimizer)"** option exists and is checked. The same section has the **Clear U# Optimizer cache** button.

The first compile after installation is a **full** compile (it builds the fingerprint cache and the assembly cache); incremental behaviour starts afterwards. An existing version 5 cache is migrated automatically; a 1.0.0 cache (version 4) is discarded and rebuilt once. If the assembly cache is missing, the next compile that needs it simply emits once and repopulates it.

> If the Console shows `error CS`, check that your `com.vrchat.worlds` is exactly **3.10.6**. Do not force this on a different version — re-derive the patch from that version's sources instead.

---

## Usage

### The incremental toggle

**Project Settings → Udon Sharp → Compiler → Incremental compile (U# Optimizer)**

- ✅ On (default): only programs whose own files or dependencies changed are rebuilt; the rest reuse their existing program assets.
- ⬜ Off: every compile rebuilds all programs (identical to stock behaviour — useful for troubleshooting).

Note that **forced full compiles still bypass the cache**: U#'s Force Compile menu item, switching build targets, and `UdonSharpProgramAsset.CompileAllCsPrograms(forceCompile: true, ...)`.

### How to tell it is working

The Console gains lines like:

```
[U# Optimizer] incremental: compiling 1/53 programs, 52 unchanged skipped
[U# Optimizer] incremental: 52 unchanged programs reused from cache
[UdonSharp] Compile of 1 script finished in 00:05.632
```

Full compiles still log `Compile of 53 scripts finished in 00:26.997`. With probes on, a method-only edit that reuses the cached assembly also prints `[U# PROBE] Roslyn Emit: skipped (cached assembly)`.

### Clearing the incremental cache

Use **Project Settings → Udon Sharp → Compiler → Clear U# Optimizer cache**. It deletes `Library/UdonSharpCache/UdonSharpIncrementalCache.json`, `Library/UdonSharpCache/UdonSharpIncrementalAssembly.dll`, and `Library/UdonSharpCache/UdonSharpIncrementalAssembly.json`, resets the in-memory cache, and the next compile is a full compile; existing program assets are unaffected. You can still delete those files manually.

### Re-running the measurements

Set `UdonSharpIncrementalCache.ProbeEnabled` to `true` (top of `Editor/Compiler/UdonSharpIncrementalCache.cs`). The Console then prints `[U# PROBE]` timings per phase (Setup / Roslyn Emit / Bind / Emit + Assembly / per-program emit / uasm sub-steps). **Enable it for diagnostics only** — the probes add overhead.

---

## Uninstall / rollback

1. Close Unity.
2. Restore your backup (or reinstall `com.vrchat.worlds` 3.10.6 from VRChat Creator Companion / the official SDK).
3. Optionally delete `Library/UdonSharpCache/UdonSharpIncrementalCache.json`, `UdonSharpIncrementalAssembly.dll`, and `UdonSharpIncrementalAssembly.json`.
4. Reopen Unity; the settings toggle disappears with the patch.

If the project is a git repo and this patch is the only change, `git apply -R patch/udonsharp-compile-opt.patch` reverses it.
If you installed with the script, run `install.ps1 -Project <path> -Revert`: it restores the originals from `.backup/<timestamp>` and deletes the added `UdonSharpIncrementalCache.cs`.

---

## Caveats / known limitations

- **Upgrading the VRChat SDK overwrites these files** (the VRChat package manager replaces the whole package). Re-apply the patch after an upgrade, and only onto sources that still match 3.10.6's layout.
- `Packages/.gitignore` contains `com.vrchat.*/`, which ignores the entire package directory: the **new** `UdonSharpIncrementalCache.cs` will not show up in `git status`. Run `git add -f` once before committing.
- **Peak memory is still ≈9.9 GB**: the 41 MB uasm string, the 920k instruction objects and the assembler's intermediate structures all remain. Reducing memory requires bypassing the text assembler (building `IUdonProgram` directly) — out of scope here.
- **Editing `level.cs` still costs ≈26 s**: `NecroLevel` is a single program, so its emit + assembly cannot be parallelised. Going faster requires splitting that program (at the cost of `SendCustomEvent` calls across behaviours).
- The incremental dependency check is a **heuristic** derived from the previous uasm (`# Calling Type.Member(` and similar symbols). Deleting files, a missing cache or missing program assets fall back to a full compile; if you suspect a missed rebuild, use Force Compile or switch the toggle off temporarily.
- **Debug info remains mandatory**: the Roslyn version bundled with U# has no `DebugInformationFormat.None`, so `buildDebugInfo` cannot be turned off.

---

## License and disclaimer

- This is an **unofficial** project, not affiliated with or endorsed by VRChat Inc.
- The seven files under `dist/` are modified copies of **VRChat SDK - Worlds 3.10.6**, © VRChat Inc., and remain governed by the [VRChat SDK License](https://hello.vrchat.com/legal/sdk) — see [NOTICE.md](NOTICE.md).
- This project's own additions (`UdonSharpIncrementalCache.cs`, the `U#_OPT` hunks, the install script and docs) are released under the [WTFPL](LICENSE) (Do What The Fuck You Want To Public License).
- Use at your own risk. If you are a rights holder and want these files removed, open an issue and they will be taken down promptly.

---

## Implementation notes (for maintainers)

- Entry point: `UdonSharpProgramAsset.CompileAllCsPrograms(bool forceCompile, bool editorBuild)` → `UdonSharpCompilerV1.Compile(options)`.
- Phases: Setup → Roslyn Compile → root discovery/filter → Roslyn Emit (or cached assembly) → Bind → Emit + Udon Assembly → (main thread) ApplyProgram / Rehash / Scene Fixup.
- Filtering point: inside `UdonSharpCompilerV1.Compile(context, options)`, `UdonSharpIncrementalCache.Filter(...)` now runs **before Roslyn Emit** and narrows `rootTypes` to `rootTypesToCompile`; Bind and Emit only process that subset, while `BuildUdonBehaviourInheritanceLookup` still uses the full set. When `rootTypesToCompile` is empty, the compile returns without emitting at all.
- Main incremental cache format: `{ version: 5, files: [{ path, hash }], programs: [{ path, deps }] }` in `Library/UdonSharpCache/UdonSharpIncrementalCache.json`.
- Assembly cache: `UdonSharpIncrementalAssembly.dll` plus `UdonSharpIncrementalAssembly.json` (version 1) in the same directory. The JSON records a per-type field signature (type/base chain, field name/type/attributes, constant/default initializer). A cached assembly is reused only when every root to compile has a matching signature and no explicit constructor; otherwise the compiler emits normally and overwrites the cache.
- Probe switch: `UdonSharpIncrementalCache.ProbeEnabled`.

## Version

- Patch baseline: `com.vrchat.worlds` 3.10.6 (Unity 2022.3.22f1)
- Files: 7 (1 of them new)
- Patch size: ≈57 KB (`udonsharp-compile-opt.patch`)
