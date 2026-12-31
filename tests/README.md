# Offline verification

Requires Python 3.10+, Git, .NET 10 SDK, Windows PowerShell 5.1 and a locally available stock Worlds 3.10.6 package. No Unity process, network access or actual Unity project is required.

~~~powershell
$sdk = 'D:/Downloads/vrc-get-com.vrchat.worlds-3.10.6.zip'
python -B tests/run.py --sdk $sdk
~~~

You can omit `--sdk` when the matching vrc-get ZIP is in the default Windows VCC cache. Pass `--v11 <path-to-v1.1.zip>` for an additional upgrade and revert test. Only the seven known sources are read from the previous archive. The eighth file, `Value.cs`, must match the stock SDK for v1.1. Use `--only compiler`, `--only values`, `--only installer` or `--only patch` to isolate a group. Use `--shell pwsh` to exercise PowerShell 7.

- The compiler host builds the production cache and extracts the assembly input collection, options, direct and public entry points, queue dispatch, filtering and Roslyn emit/load statements directly from the compiler sources. It references Roslyn from the pinned SDK and uses stand-ins for Unity APIs, task completion and program assets. Test methods generate small in-memory C# assemblies, including field defaults. The host must be updated if the compiler integration boundaries move.
- The selection tests run the production bind dispatch, per-program reference export traversal and post-bind filter. Roslyn resolves explicit peer calls in a reduced binder. Tests check exact emitted sets and skip flags for siblings, multiple generations, partial classes, overrides, inherited defaults, static methods, overload changes, the last remaining caller and undo. They cover fallback for signature changes, directives, shifted helper lines, multiple files, failed export lookup, old caches and damaged snapshots. Actual U# binding and exported Udon code require Unity.
- The value tests compile the production Value and ValueTable implementations with a reduced emit context. They check constant identity, null handling, child tables, alias lifetime and copy order, including 256 deterministic randomized rounds.
- Installer tests run real script copies on temporary SDK files. They include two projects, repeated installs, failed writes and restores on Windows, modified files, metadata, missing backups, package changes and paths with spaces and brackets.
- Patch tests check the package version, all manifest paths and stock and patched SHA-256 values. They run forward and reverse checks and compare every byte, with Git line-ending conversion disabled. The reverse direction restores existing upstream whitespace.
- Each failed check must produce a nonzero process exit. An unreadable-snapshot warning is expected during the deliberate corruption test. The suite does not run Unity import, U# binding, Udon assembly, scene fixup, upload or client execution.

After editing `dist`, maintainers can regenerate the patch and payload digests with `python -B scripts/rebuild.py --sdk $sdk` and rerun the suite. The manifest also pins the pre-install stock and v1.1 digests. Review changes to those separately. Keep SDK ZIPs and test outputs out of the repository.

## Unity cross-check

Use a disposable project on the pinned SDK. In a fixture with two concrete siblings, an abstract behaviour base and an unrelated third program, give the base a protected overload. Have one sibling call the overload on another instance of its own type. Compile once with a clean cache. Save the output and export names of **all** three programs.

1. Change just an instance method body on the other sibling. It should be the only program regenerated. Check that it still exports the required overload. Undo the edit and recheck.
2. Change a base method body. Both siblings should rebuild. Check that the unrelated program stayed unchanged.
3. Remove the last external call to the protected method, then restore it. Both operations must refresh the two siblings. A second redundant call should only affect the caller.
4. At each changed input, save the incremental result before forcing a full compile. Check the two results for the same exported names, field values, sync and network metadata, program behavior and instruction layout after relocation. A count alone cannot detect an overload swap.
5. Reopen the editor and confirm that the unmodified project reuses the snapshot. Force a full build and verify the client and editor paths independently. Client-mode compilation must rebuild all programs.

These steps complement the offline host. No private Unity project, compiled output or benchmark asset is part of this distribution.
