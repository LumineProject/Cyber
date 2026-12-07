# Contributing to Cyber / Lumine

Use a new branch and a clean checkout. Install .NET SDK 10, Python 3.10+. Run `python scripts/release.py verify` before opening a PR. Add regression tests for changes in compiler semantics, IR lowering, runtime or package resolution. Keep platform-specific code in platform tooling and portable library code in `stdlib/src`. Do not commit generated binaries, package caches, credentials, machine paths or release archives.

Use the existing project and namespace structure; avoid changing ABI/file-format versions accidentally. Explain compatibility changes and update the documentation/changelog when needed. For native/mobile changes include the target, host toolchain version and relevant tests. No contribution license terms are established by this document; the repository owner must choose the project license before accepting open-source contributions.

## Source style

Use tabs for indentation, attached opening braces (AT&T/K&R style), one executable statement per line and readable multiline expressions. Run `python scripts/format-source.py` and `python scripts/format-source.py --check`. Run `python scripts/docs/generate.py` after source edits. For C# further syntax-aware whitespace formatting is available with `dotnet format whitespace LumineRuntime.slnx --no-restore`; for C/C++ use `.clang-format`. Do not reformat raw string contents, multiline macro text, or diagnostic fixture corpus. YAML uses spaces by specification.
