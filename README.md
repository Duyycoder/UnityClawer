# UnityClawer

Clean-room CLI orchestrator for extracting the maximum useful code representation from
authorized Unity Android packages.

This implementation is new and standalone. It does not reference, modify, compile, or
copy source from the `AssetRipper/` and `AssetStudio/` directories in this workspace.

## Current capabilities

- Safe ingest for APK, AAB, APKS, XAPK, APKM, OBB, ZIP, and extracted folders.
- Split/module-preserving extraction: colliding `classes.dex` files are not overlaid.
- SHA-256 provenance and artifact inventory.
- Unity Mono/IL2CPP, DEX, ABI, native library, and protected-metadata detection.
- External adapters for jadx, apktool, dex2jar + Vineflower/CFR, ILSpy, Cpp2IL,
  Il2CppDumper, and Ghidra headless.
- IL2CPP metadata mapping: applies the binary's relocations to the addresses Cpp2IL
  could not lift, then names them from Il2CppDumper's maps. String literals are written
  back into the code; type tokens, method targets and field offsets become comments.
  On the sample app this resolves 95.7% of the data loads Cpp2IL left as raw addresses.
- Project assembly: one folder of readable C#, with the app's own code separated from
  bundled SDKs and engine code.
- Ghidra script that exports decompiled pseudo-C per function.
- Partial-success behavior: one failed/missing backend does not discard other output.
- JSON, HTML, logs, and machine-readable manifest output.

## Build

```powershell
dotnet build .\UnityClawer.slnx
```

## Run

```powershell
dotnet run --project .\src\UnityClawer.Cli -- rip game.apk
```

`rip` is the whole tool in one command: it runs every stage that contributes to C#
and writes `<output>/project`, where `game/` holds the app's own code, `libraries/`
holds bundled SDKs, and `README.md` explains what the output is and is not. Output
defaults to `game-recovered` beside the input, and re-running the same command
continues an interrupted run.

By default `rip` skips the branches that cost hours without changing the C#: Ghidra
over every native library, the alternate jadx modes, and the DEX-to-JVM fallback.
Pass `--deep` to run them.

`analyze` is the same pipeline with every knob exposed, for tuning rather than for
getting code out:

```powershell
dotnet run --project .\src\UnityClawer.Cli -- analyze game.apk -o ripped --profile max
```

The `max` profile is the default and favors recovery coverage over speed, RAM, and
output size.

The IL2CPP mapping stage runs as part of `analyze`. It can also be re-run on its own,
which is worth doing after changing how addresses are resolved, since it needs neither
Cpp2IL nor Il2CppDumper to run again:

```powershell
dotnet run --project .\src\UnityClawer.Cli -- map-il2cpp `
  --binary ripped\raw\<module>\lib\arm64-v8a\libil2cpp.so `
  --dumper ripped\unity_il2cpp\il2cppdumper\<pair> `
  --source ripped\unity_il2cpp\recovered_csharp\<pair>\Assembly-CSharp `
  -o ripped\unity_il2cpp\mapped_csharp\<pair>\Assembly-CSharp
```

External tools are detected through `PATH`. Use `--tools tools.local.json` to provide
explicit commands. Copy `tools.example.json` and adjust paths; do not commit local
machine paths or licensed binaries.

## Output

- `project/`: the deliverable — recovered C# split into `game/` and `libraries/`,
  with a `.csproj` per assembly and a `Recovered.slnx` so an IDE can index it.
  Decompiler bookkeeping is stripped and resolved addresses are left as
  `// il2cpp:` comments. It is for reading, not for building.
- `inventory.json`: every extracted module/artifact and SHA-256.
- `report.json` / `report.html`: detection and backend outcomes.
- `manifest.json`: input, tools, and generated output provenance.
- `android/`: jadx variants, apktool smali/resources, JVM fallback variants.
- `unity_mono/`: ILSpy C# output.
- `unity_il2cpp/`: Cpp2IL recovered DLL/C#, Il2CppDumper metadata/symbols, and
  `mapped_csharp/` — the recovered C# with addresses resolved. The unmapped
  `recovered_csharp/` is kept alongside it, so the join is never destructive.
- `native/`: Ghidra pseudo-C.
- `raw/`: preserved container, split APKs, and module artifacts.
- `logs/`: exact command, stdout, stderr, timeout, and exit code per backend.

No decompiler can guarantee the original source. IL2CPP and native outputs may contain
only metadata, broken recovered IL, or pseudo-C; the report keeps those states separate.
