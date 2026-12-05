# Changelog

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
