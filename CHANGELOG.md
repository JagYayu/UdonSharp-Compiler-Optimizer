# Changelog

## 1.2 — 2026-12-31

- Route direct SDK and public compilation through the same settings. Refresh source lists and defines per build. Always rebuild for client, explicit force, disabled incremental compilation and context switches. Drain older requests before synchronous builds and report apply failures to the SDK.
- Replace the previous source/UASM heuristic with a format 9 editor snapshot keyed by effective defines, build environment, references and program identities. The first editor build replaces previous snapshots.
- Bind all programs for eligible inheritance edits. Regenerate the declaring program and descendants, then include any other program that gained or lost a required non-public export. This fixes missing inherited entry points after editing a single leaf.
- Use Roslyn symbol resolution to select consumers of eligible helper and constant changes. Check all bound reference exports before selective generation, including private void callbacks and integer field defaults on direct sealed roots. Fall back to a full build on uncertain changes.
- Track copy-on-write references in Value.cs, preserve allocation order on flush, avoid linear scans for common immutable constants and reuse the ordered assembly values for heap sizing.
- Remove persisted Roslyn assembly reuse. Always emit for a nonempty selection. Invalidate old snapshots before replacing outputs and publish only after successful application and scene fixup. Some edits will be slower than v1.1.
- Validate all eight payloads and Worlds 3.10.6 before installation. Record a verified, per-project baseline for stock and v1.1 upgrades. Refuse local edits, mixed states and unowned reversions. Replace the old force option with preflight, verification and recoverable undo.
- Add [offline regression tests](tests/README.md) and a reproducible patch and digest generator. Isolated Windows editor and client-mode U# compilation checks have run. Complete world builds and in-game validation are pending.

### Verification

On Windows with Unity 2022.3.22f1 and Worlds 3.10.6, 41 isolated compilation scenarios passed. In a 70-program project, editing and reverting one derived behaviour regenerated only that program and retained all seven required editor entries. A shared base edit rebuilt three programs. Removing and restoring the last cross-program call to a protected method updated 25 programs. The results depend on the project’s inheritance and call graph.

### Earlier versions

[v1.1](changelogs/v1.1.md) · [v1.0.2](changelogs/v1.0.2.md) · [v1.0.1](changelogs/v1.0.1.md) · [v1.0](changelogs/v1.0.md)
