# XenoAtom.UnixTools

This is a .NET 11 library for Unix tooling at **build time and runtime**, including
NativeAOT environments. Keep archive and filesystem operations usable without a host
Unix installation. Native utilities belong in interoperability tests only.

## Layout

- `src/XenoAtom.UnixTools.slnx` contains the library and MSTest suite.
- `src/XenoAtom.UnixTools/`: Unix paths and in-memory filesystem.
  `UnixInode` owns metadata and contents shared by hard links. Entries own a name and parent.
- `Cpio/` and `Erofs/` in the library contain the readers, writers, layout helpers and filesystem adapters.
  Use `XenoAtom.UnixTools.Cpio` and `XenoAtom.UnixTools.Erofs` for the format APIs.
  Keep shared Unix types in `XenoAtom.UnixTools`.
- `src/XenoAtom.UnixTools.Tests/`: managed tests and optional native interoperability checks.
- `readme.md` is also the NuGet readme. Update examples and support limits with public behavior.

## Build and verification

Run from `src/` so `global.json` selects the SDK:

```sh
dotnet build -c Release
dotnet test -c Release
dotnet pack XenoAtom.UnixTools -c Release --no-build
```

For format changes, also run the native tests. Set `UNIXTOOLS_NATIVE=docker` in the
process environment before `dotnet test -c Release` (see the readme). This works with
Linux containers on Windows, macOS and Linux. The test defaults to Docker on GitHub Actions.
A skipped native test is not evidence of interoperability. Do not mount images or extract untrusted paths on the host.

- Keep dependency versions in `src/Directory.Packages.props`; do not add versions to project references.
- Keep `IsAotCompatible` enabled. Investigate trimming/AOT warnings instead of suppressing them.
- `dnx dotnet-releaser@0.25.5 -- build dotnet-releaser.toml` checks the release build locally.
  Publishing uses GitHub OIDC and NuGet trusted publishing; do not add API keys or publish from local checks.

## Implementation conventions

- Follow `.editorconfig`, the existing license header, nullable annotations and XML docs for public APIs.
- Use Unix path rules on every host. Preserve links, mode bits, ownership and timestamps where the format supports them.
- Parse on-disk fields with explicit endianness and checked ranges. Reject unsupported layouts rather than guessing.
  Never trust image lengths, offsets, names or link graphs. Keep input stream ownership explicit.
- Prefer spans, bounded buffers and streaming over materializing images. Return rented buffers on exceptional paths too.
- Add focused regression tests for boundary sizes, invalid data and stream lifetimes. Check both directions against
  independent tools; a managed round trip alone can hide a matching reader/writer error.
