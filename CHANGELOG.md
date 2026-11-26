# Changelog

## 1.0.0 — 2026-11-26

First public release.

### Added
- Incremental U# compile: only programs whose source files or dependencies
  changed are recompiled; results are cached in
  `Library/UdonSharpCache/DSHIncremental.json`.
- **Incremental compile (DSH)** toggle under
  *Project Settings → Udon Sharp → Compiler* (on by default).
- Optional profiling probes (`DshIncremental.ProbeEnabled`) for per-phase timings.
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
