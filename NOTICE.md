# NOTICE

This repository is an **unofficial** optimization patch for the UdonSharp compiler
that ships with the VRChat SDK. It is not affiliated with, endorsed by, or
supported by VRChat Inc.

## Third-party code

Seven editor source files under `dist/Packages/com.vrchat.worlds/` are modified
versions of files from **VRChat SDK - Worlds 3.10.6** (`com.vrchat.worlds`),
© VRChat Inc. The Git patch also includes SDK source context. The SDK-derived
material remains subject to the [VRChat SDK license](https://hello.vrchat.com/legal/sdk).
Use a licensed copy of the matching SDK and review the applicable terms before
use or redistribution. This notice grants no additional rights to SDK material.

UdonSharp was originally created by Merlin. This project targets the compiler
bundled with VRChat Worlds.

## This repository's own code

The original optimizer contributions, including the installation scripts,
documentation, regression tests and `UdonSharpIncrementalCache.cs`, are
provided under the WTFPL. See [LICENSE](LICENSE). The project license applies
only to these contributions.
