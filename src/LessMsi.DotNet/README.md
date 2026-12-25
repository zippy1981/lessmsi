# lessmsi on modern .NET

`LessMsi.DotNet.csproj` builds the command line on .NET 10, next to the .NET Framework projects,
which it doesn't change. It compiles the same `LessMsi.Core` and `LessMsi.Cli` sources.

```sh
dotnet build -c Release src/LessMsi.DotNet
```

To run it on Nano Server, publish it with its runtime:

```sh
dotnet publish -c Release -r win-x64 --self-contained src/LessMsi.DotNet
```

`src/LessMsi.DotNet.Tests` extracts the .NET Framework tests' packages and compares the result with
their expected listings:

```sh
dotnet test -c Release src/LessMsi.DotNet.Tests
```

The code in `Compat` replaces what only works on .NET Framework or needs Windows:

| Needed | Replaced by |
| --- | --- |
| `wix.dll` and `msi.dll` | A managed MSI database reader |
| `System.IO.Packaging.StorageRoot` | [OpenMcdf](https://github.com/ironfede/openmcdf) |
| `libmspackn.dll` and `mspack.dll` (32-bit) | Managed cabinet, MSZIP and LZX code. Quantum isn't supported |
| `LessIO` | `System.IO`, which handles long paths |

The GUI isn't built.
