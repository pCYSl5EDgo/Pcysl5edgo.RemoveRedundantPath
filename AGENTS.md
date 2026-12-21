# AGENTS.md

## Commands

- `dotnet build -c Release` — build the project

## Tools (this machine)

- `C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\Llvm\x64\bin\llvm-objdump.exe` — native disassembly (e.g. ReadyToRun images)
- `C:\Program Files\Microsoft Visual Studio\18\Community\VC\Tools\MSVC\14.52.37025\bin\Hostx64\x64\dumpbin.exe` — PE/native inspection
- JIT disassembly (no extra tool): set `DOTNET_TieredCompilation=0`, `DOTNET_JitDisasmAssemblies=<AssemblyName>`, `DOTNET_JitDisasm=<FullTypeName>:*` (e.g. `Pcysl5edgo.RedundantPath.BitSpan:*`) and run the built dll; listings print before each method's first optimized JIT.
- Not on PATH (checked 2026-12-21): `ilspycmd`, `ikdasm`, `ildasm`, `dotnet-dump`, `vsjitdump`, `objdump`, `ndisasm`, `r2`/`radare2`.
- BenchmarkDotNet 0.16.0-preview.2 `DisassemblyDiagnoser` (ships Iced/Capstone under the benchmark `bin`) — currently commented out in `Benchmarks.FullPath.cs:10` and `Benchmarks.RelativePath.cs:9`; enable it on a dedicated benchmark class to disassemble `BitSpan` call paths.

## Platform requirements

- .NET 11 以降の Windows 最小ハードウェア要件: ARM は「armv8.2-a + RCPC」、x86/x64 は「x86-64-v2」。

## Benchmarks

- ベンチマークを実行したら、その結果をコミットする。`BenchmarkDotNet.Artifacts/` は gitignore 対象のため、結果はコミットメッセージ本文に要約して記録する（過去の記録コミット `Benchmark: record WindowsBenchmarks results from artifacts` の形式に倣う）。

## Temporary files

- 一時的な書き込み（コミットメッセージの下書きなどリポジトリ外のファイル）は、用事が済んだら必ず削除し、控えを残さない。
