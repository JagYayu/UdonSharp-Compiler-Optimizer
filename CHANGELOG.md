# Changelog

## 1.1 — 2026-12-11

### Fixed / optimized
- No-change compiles no longer pay Roslyn Emit. Semantic models, root discovery and `UdonSharpIncrementalCache.Filter(...)` now run first; when `rootTypesToCompile` is empty the compiler returns before emitting. Test project: **0.6–1.6 s** for `0/63` (was 8.1 s, dominated by a 7.3 s emit that produced nothing).
- Method-only edits to field-safe U# behaviours can reuse the last Roslyn assembly instead of emitting it. The assembly and a per-type field signature are persisted in `Library/UdonSharpCache/UdonSharpIncrementalAssembly.dll` and `UdonSharpIncrementalAssembly.json`. Reuse requires every root to compile to have a constant/default field initializer throughout its base chain up to `UdonSharpBehaviour`, no explicit constructor, and an unchanged signature; otherwise the compiler emits normally. Test: `1/63` method-only edit **7.7 s** (was 14.4 s), with `Roslyn Emit: skipped (cached assembly)`; changing `delayInterval` from 1 to 2 correctly forced a fresh emit (17.2 s in the U# compile). U# Bind remains ~6.5 s and is now the dominant phase.
- **Base-class edits invalidate subclasses.** The incremental filter now walks each root type's base chain and marks a program dirty when a changed file declares one of those base types. Base methods are inlined into the subclass UASM and do not always leave a `# Calling` dependency comment. Test: editing `ComponentSynchronized` selected **5/64** programs (`HealthComponent`, `ObjectComponent`, `PositionComponent`, `BeatComponent`, `ControllableComponent`) instead of 0. Cache schema and version remain 5.
- **Clear U# Optimizer cache** now also deletes the assembly cache files.

### Changed
- The incremental filter runs before Roslyn Emit; the main cache remains version 5 and the new assembly cache is version 1.
- Both assembly cache files are disposable `Library/` artifacts; a missing or unreadable cache falls back to a normal emit.
- `scripts/install.ps1` now refreshes the copied files' timestamps after install and revert, so Unity reimports the patched compiler instead of keeping a stale `UdonSharp.Editor.dll`.

### Verified
- Test project: 63 U# programs. Full compile 39.2 s; no-change compile 0.6–1.6 s; method-only edit 7.7 s; field-default change 17.2 s.
- Restoring the edited `BeatComponent.cs` returned it to 1,137 bytes / SHA-256 `8c0392ad586ff53e27b09dc3b354c5d68407a1c9459fa3a3fda097aab3be39f1`; the assembly cache signature recorded `delayInterval|int||1` again.
- Base-class test: after fixing the test world's MoveAnimations WIP, changing `ComponentSynchronized` selected and recompiled the 5 subclasses normally. The earlier filter-only run also selected 5/64; cache schema remains 5.

## 1.0.2 — 2026-12-08

Published release. Tag v1.0.2 points at 3939116; the pre-Emit filter, assembly cache and base-class invalidation announced with this release ship in 1.1.

## 1.0.1 — 2026-12-05

### Fixed
- Plain C# dependencies with generic calls are now tracked correctly. `HarvestDeps` used to record the whole generic signature (for example `JagYayuVRCWorldUdonSharpBehaviourExtensionsCheckRequiredFieldJagYayuVRCWorldNecrodancer`) instead of the declaring type, so changing `UdonSharpBehaviourExtensions.cs` did not invalidate the 21 U# programs that call `CheckRequiredField<T>`. It now cuts the `# Calling ...` signature at the first `<` before taking the declaring type. Cache version is now 5; the old cache is discarded once and rebuilt on the next compile.

### Added
- **Clear U# Optimizer cache** button under *Project Settings → Udon Sharp → Compiler*. It deletes the incremental cache and resets the in-memory cache; the next compile is a full compile. The button calls `UdonSharpIncrementalCache.ClearCache()`.

### Changed
- Log prefix changed from `[DSH]` to `[U# Optimizer]` (incremental compile messages, cache load/save warnings, cache clear message).
- The settings toggle is now labelled **Incremental compile (U# Optimizer)**.
- Internal source markers renamed from `DSH_OPT`/`DSH_PROBE` to `U#_OPT`/`U#_PROBE`; comment-only, no runtime behavior change.
- Renamed the incremental cache class/file to `UdonSharpIncrementalCache` and moved the cache to `Library/UdonSharpCache/UdonSharpIncrementalCache.json`. The next compile migrates an existing version 5 cache; the settings value is preserved via `[FormerlySerializedAs]`.

### Verified
- Test project: 56 U# programs, full compile 38.0 s. A comment-only edit to `UdonSharpBehaviourExtensions.cs` produced `compiling 21/56 programs, 35 unchanged skipped`; the cache lists exactly those 21 programs as depending on `UdonSharpBehaviourExtensions`, including `Music.cs`; `UIConsoleUpdater.cs` (no helper dependency) was skipped and its `.uasm` stayed byte-identical. Reverting the edit repeated the 21/56 compile and restored the original file hash in the cache.

## 1.0.0 — 2026-11-26

First public release.

### Added
- Incremental U# compile: only programs whose source files or dependencies
  changed are recompiled; results are cached in
  `Library/UdonSharpCache/UdonSharpIncrementalCache.json`.
- **Incremental compile (U# Optimizer)** toggle under
  *Project Settings → Udon Sharp → Compiler* (on by default).
- Optional profiling probes (`UdonSharpIncrementalCache.ProbeEnabled`) for per-phase timings.
- `scripts/install.ps1` — install / revert the patch into a Unity project, with backup.
- `patch/udonsharp-compile-opt.patch` — the same change as a plain `git apply` patch.

### Fixed / optimized
- `ValueTable` no longer deep-copies its parent's name set and counter map for
  every block scope (157M string insertions eliminated on the test project).
- `DirtyAllValues()` only walks dirtyable values instead of every value in the
  root table (287M → 85M visits).
- `GetConstantValue()` is memoised instead of linearly scanned (97.9M comparisons
  eliminated per compile).
- `BuildUasmStr()` preallocates its StringBuilder for large programs.

### Measured (53-program project, one 30k-line program)
- Full compile: 1–4.3 min → **26–29 s**
- Leaf-script edit: full compile → **4–6 s** (1/53 programs)
- Large dependency edit (`level.cs`): **≈26 s** (2/53 programs)
- Generated `.uasm` verified identical (53/53 SHA-256 match)

### Known limitations
- Peak memory is still ≈9.9 GB on the test project; the 41 MB uasm text and the
  closed-source assembler are unchanged.
- Editing a dependency of the single 920k-instruction program still costs ≈26 s.
- Dependency tracking is heuristic (derived from the previous uasm symbol names).
- Debug info cannot be disabled with the bundled Roslyn version.
