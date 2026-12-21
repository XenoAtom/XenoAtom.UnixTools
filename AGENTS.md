# XenoAtom.UnixTools

A .NET 11 library for Unix paths, in-memory filesystems, CPIO archives and EROFS images. It runs both at build time and at runtime, including in NativeAOT applications.

Paths and commands below are relative to the project root unless noted otherwise.

## Orientation

- Solution: `src/XenoAtom.UnixTools.slnx`
- Library: `src/XenoAtom.UnixTools/`. Shared Unix types live in `XenoAtom.UnixTools`. `Cpio/` and `Erofs/` contain readers, writers and filesystem extensions. `Tar/` bridges `System.Formats.Tar` to the in-memory filesystem; keep the tar codec in the BCL.
- Tests: `src/XenoAtom.UnixTools.Tests/` (MSTest), including native interoperability checks.
- Docs to keep in sync with behavior: `readme.md` (also the NuGet readme). Document supported formats, limitations and migration steps for breaking changes.

## Build & Test

```sh
# From the project root. src/global.json selects the SDK.
cd src
dotnet build -c Release
dotnet test -c Release
```

For format changes, run the native interoperability test as well. A managed round trip alone can hide matching reader and writer bugs.

- On Windows, macOS or Linux, start Docker with Linux containers and set `UNIXTOOLS_NATIVE=docker` before running the tests. See `readme.md` for shell-specific commands.
- On Linux, `UNIXTOOLS_NATIVE=local` uses installed tools instead. On GitHub Actions the test defaults to Docker. Elsewhere it skips unless explicitly enabled.
- To run only the native test from `src/`, use `dotnet test -c Release --filter TestCategory=Native`. Verify that it ran rather than skipped.

All tests must pass and docs must be updated before submitting.

## Contribution Rules (Do/Don't)

- Keep diffs focused; avoid unrelated refactors, formatting changes and unnecessary dependencies.
- Follow existing patterns, naming and license headers. Prefer clarity over cleverness.
- Manage NuGet versions centrally in `src/Directory.Packages.props`. Omit versions from `PackageReference` items.
- New or changed behavior requires tests. For bugs, write a failing regression test first, then fix the cause.
- All public APIs require XML docs (avoid CS1591). Document thrown exceptions and stream ownership, including how long the backing reader must stay open.
- Keep native filesystem tools out of the library. Use them only in tests, in isolated temporary directories. Do not mount images or extract untrusted paths on the host.

## C# Conventions (Project Defaults)

- Naming: `PascalCase` for public members, types and namespaces; `camelCase` for locals and parameters; `_camelCase` for private fields; `I` prefix for interfaces.
- Style: follow the surrounding code. Use file-scoped namespaces for new files, `using` directives outside the namespace (`System` first) and `var` when the type is obvious.
- Nullability: respect annotations. Use `ArgumentNullException.ThrowIfNull()` and prefer `is null` / `is not null`. Justify warning suppressions in a comment.
- Exceptions: validate inputs early and throw specific exceptions with meaningful messages. Distinguish malformed data from unsupported format features.
- Async: use the `Async` suffix, avoid `async void` except for event handlers and use `ConfigureAwait(false)` in library code. Consider `ValueTask<T>` on hot paths.

## Performance / AOT / Trimming

- Prefer streaming and bounded buffers over materializing whole images. Use spans for parsing, `stackalloc` for small fixed-size buffers and `ArrayPool<T>` for reusable buffers. Return rented buffers on exceptional paths too.
- Keep `IsAotCompatible` enabled. Investigate AOT and trimming warnings. Avoid reflection; prefer source generation and annotate unavoidable reflection appropriately.
- Use `sealed` for classes not designed for inheritance.

## API Design

- Follow .NET guidelines. Keep APIs small and hard to misuse. Prefer overloads over adding optional parameters to existing signatures. Consider `Try*` methods alongside throwing versions.
- Preserve compatibility for released APIs. Mark obsolete APIs with `[Obsolete("message", error: false)]` before removal unless an explicit breaking change is planned.
- Apply Unix path semantics on every host. Names and parents belong to directory entries; hard links share a `UnixInode`, including its metadata and contents.
- Parse on-disk fields with explicit endianness. Validate lengths, offsets, names and link graphs before using them. Test boundary sizes, malformed data, links and stream lifetimes.

## Git / Pre-Submit

- Commit each self-contained logical step separately. Use an imperative subject under 72 characters. Reference issues when relevant and do not delete unrelated local files.
- Start commit subjects with a dotnet-releaser autolabel prefix: `Breaking Change`, `Add`, `Fix`/`Bugfix`, `Enhance`/`Refactor`, `Improve Perf`, `Add`/`Improve`/`Fix`/`Update` followed by `ci`/`doc`/`test`/`example`/`translation`/`accessibility`, or `Update Depend...`/`Bump <dependency>` for dependencies. Put issue references at the end in parentheses, e.g. `Fix CPIO link padding (#18)`.
- For a local release build without publishing, run `dnx dotnet-releaser -- build dotnet-releaser.toml` from `src/`. Do not pin the tool version. `.github/workflows/ci.yml` uses the shared dotnet-releaser action and NuGet trusted publishing via GitHub OIDC. Do not add a NuGet API key.
- Checklist: each logical step committed; build and tests pass; native checks run for format changes; docs and XML comments updated; behavior covered by tests.

## Local References

- `../XenoAtom.Melody/` consumes UnixTools in its OS builder. See `src/XenoAtom.Melody.Builder/Disk/` there for image-building use cases.
- Other XenoAtom projects, such as `../XenoAtom.Terminal/`, provide examples of shared build and release conventions.
