# CYLIB v3 — verified portable IR and generic templates

## Changes

CYLIB no longer publishes ordinary `.cyber` implementation bodies as the only
representation of a library. `pack-source-library` now runs the Cyber parser,
semantic resolver and Low IR compiler first. A compilation error prevents the
package from being written. A built v3 package contains:

- `SYMB`: public type and function interfaces, including overloaded methods.
- `IRBC` (format v5): verified Low IR instructions, constants, string and host
  import tables, semantic function identities, and reflection metadata.
- `CSRC`: a declaration/template projection. Ordinary function and method bodies
  are stripped, while open generic bodies stay available for monomorphization.
  Concrete constructors retain a syntactically valid *empty* body in CSRC and
  use the compiled constructor IR implementation at link time.
- `DEPS`/`MANF`/`STRS`: dependency and packaging metadata.

The consumer resolves ordinary calls from IRBC and relocates function, constant,
string, host-import and function-address indices into its own Low IR module.
Open generics are still compiled when instantiated by a consumer. Importing a
CYLIB does not recompile the stripped ordinary function implementations.

The reader rejects CYLIB v2 and source-only packages. **This is intentionally
incompatible with all existing `.cylib` files**, including the old copies of
`stdlib/compiled` and the `stdlib` directory next to `cyberc`/`cyber`.

## Upgrade on Windows

From a PowerShell window with .NET 10 SDK installed:

```powershell
cd D:\Lumine\LumineRuntime
.\build-stdlib.ps1 -Configuration Release -Clean
dotnet run --project tests/Cyber.Compiler.Tests -c Release
dotnet build src/Cyber.Build -c Release
.\build-stdlib.ps1 -Configuration Release -SkipCompilerBuild -Clean
```

`build-stdlib.ps1` now computes a dependency order, packages each module into
an isolated temporary directory, runs `library-verify`, and optionally runs the
Python binary audit and duplicate-type audit. Existing installed packages are
left alone until **all** modules have passed verification. The final CLI build
may copy standard library assets into its output, so rerun the stdlib script
after building Cyber.Build to refresh its private `stdlib` directory.

You may also compile a single library:

```powershell
dotnet src\Cyber.Compiler\bin\Release\net10.0\cyberc.dll pack-source-library my/math .\math.cyber .\math.cylib 0.17.0
dotnet src\Cyber.Compiler\bin\Release\net10.0\cyberc.dll library-verify .\math.cylib
python scripts\audit-cylib.py .\math.cylib
```

## Limitations and outstanding verification

- The available build environment did **not** contain the .NET SDK or
  PowerShell. Compilation of the modified C# code, the Cyber regression suite,
  and a complete verified standard-library rebuild remain untested here.
- `IRBC` currently has no relocatable module-global storage. Packing a library
  with runtime globals is **rejected**, rather than silently producing an
  incorrect binary.
- Native-only inline assembly and unsupported target-specific opcodes cannot
  be included in a portable IR module. They require a native package target.
- Source remains for generic bodies and compiler-dependent declarations.
  Property accessor implementations and other generated language constructs
  still need broader IR-only projection support in future iterations.
- Packing uses the Lumine target; target-specific conditional declarations
  need separate target-aware distribution if their implementations differ.
- The script intentionally does not change user application projects.

A compilation error from `build-stdlib.ps1` is now a release-blocking stdlib
error **at library build time** instead of a delayed error in a consuming
project. Do not distribute a partially verified stdlib set.
