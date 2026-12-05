# NOTICE

This repository is an **unofficial** optimization patch for the UdonSharp compiler
that ships with the VRChat SDK. It is not affiliated with, endorsed by, or
supported by VRChat Inc.

## Third-party code

The files under `dist/Packages/com.vrchat.worlds/...` are modified excerpts of
**VRChat SDK - Worlds 3.10.6** (`com.vrchat.worlds`), © VRChat Inc.
They remain subject to the VRChat SDK License:
<https://hello.vrchat.com/legal/sdk>

UdonSharp was originally created by Merlin. The version distributed inside the
VRChat SDK has been substantially modified by VRChat Inc. (including the v1
Roslyn compiler this patch targets); the files in dist/ come from that version
and are therefore subject to the VRChat SDK License, not to Merlin's original
MIT grant.

If you are a rights holder and believe this repository should not contain these
files, please open an issue and they will be removed promptly. The patch itself
(`patch/udonsharp-compile-opt.patch`) contains only a diff against the SDK
sources, which is why applying the patch to your own licensed copy of the SDK is
the recommended installation method.

## This repository's own code

The install scripts, documentation and the incremental-compile implementation
added by this project (`dist/.../Editor/Compiler/UdonSharpIncrementalCache.cs` and the
`U#_OPT` marked hunks) are provided under the WTFPL (Do What The Fuck You Want
To Public License), see `LICENSE`.
