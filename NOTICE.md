# NOTICE

This repository is an **unofficial** optimization patch for the UdonSharp compiler
that ships with the VRChat SDK. It is not affiliated with, endorsed by, or
supported by VRChat Inc.

## Third-party code

The files under `dist/Packages/com.vrchat.worlds/...` are modified excerpts of
**VRChat SDK - Worlds 3.10.6** (`com.vrchat.worlds`), © VRChat Inc.
They remain subject to the VRChat SDK License:
<https://hello.vrchat.com/legal/sdk>

UdonSharp itself was originally published by Merlin (MIT); the UdonSharp code
inside the VRChat SDK is redistributed by VRChat as part of the SDK.

If you are a rights holder and believe this repository should not contain these
files, please open an issue and they will be removed promptly. The patch itself
(`patch/udonsharp-compile-opt.patch`) contains only a diff against the SDK
sources, which is why applying the patch to your own licensed copy of the SDK is
the recommended installation method.

## This repository's own code

The install scripts, documentation and the incremental-compile implementation
added by this project (`dist/.../Editor/Compiler/DshIncremental.cs` and the
`DSH_OPT` marked hunks) are provided under the MIT License, see `LICENSE`.
