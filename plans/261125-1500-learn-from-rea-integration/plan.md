---
title: Learn from REA (morluto/rea) and integrate into UnityClawer
created: 2026-11-25
status: pending
source: https://github.com/morluto/rea (MIT, TypeScript MCP server)
---

# Plan: áp dụng kỹ thuật từ REA vào UnityClawer

REA là MCP reverse-engineering đa nền tảng (TS). Không merge code — học **kỹ thuật** cụ thể,
re-implement bằng C# theo style hiện tại. Nếu port gần nguyên văn logic → giữ MIT notice của REA.

Reference clone (tạm, scratchpad): `rea-src/` — các file tham chiếu ghi trong từng phase.

## Mục tiêu (user, 2026-11-25)

Lấy được **logic gốc của game** (`project/game/`), không phải decompile sạch thư viện/SDK.
Metric chính = method của game có body đúng logic so với source gốc (`C:\Users\Hello\Coding\solitaire-sort-stack`).
Hệ quả: 02, 08 phục vụ trực tiếp; 04, 05, 06 là phụ (Java/SDK, metadata) — không đầu tư thêm.
Overload matcher trên riêng assembly game: 1,478/1,564 đúng, 0 sai.

## Nguyên tắc đo

Mỗi phase có metric before/after trên cùng sample APK (`solitaire-sort-stack` IL2CPP, có ground truth).
Không đo được cải thiện → không merge phase đó.

## Phases

| # | Phase | Priority | Effort | Status |
|---|-------|----------|--------|--------|
| 00 | [Baseline metrics](phase-00-baseline-metrics.md) | P0 | S | partial: script.json/dump.cs measured; merge baseline waits for Ghidra |
| 01 | [Address-keyed Ghidra bodies + ICF folding](phase-01-address-keyed-bodies-and-icf.md) | P0 | M | ICF dropped (0 ICF groups in sample); address-keyed lookup folded into 02 |
| 02 | [Overload disambiguation via script.json signature](phase-02-overload-disambiguation.md) | P1 | M | implemented; matcher 10,359/11,574 right, 0 wrong vs dump.cs (after review fixes); merge gain pending Ghidra |
| 03 | [Generic method instance seeding](phase-03-generic-instance-seeding.md) | P1 | S-M | not needed: ApplyIl2CppMetadata already seeds all 252,639 ScriptMethod incl. 155,473 generic |
| 04 | [Android Java side: ProGuard mapping + JNI libs](phase-04-android-mapping-and-jni.md) | P2 | M | done; mapping verified with real jadx on sample DEX |
| 05 | [Report evidence, limitations, APK facts](phase-05-report-evidence-and-apk-facts.md) | P2 | M | done; verified on sample APK |
| 06 | [REA side-by-side via MCP (docs only)](phase-06-rea-mcp-side-by-side.md) | P3 | S | blocked: REA needs Node >= 24.22.1 (have 24.21.0) |
| 07 | [Native IL2CPP metadata reader (deferred)](phase-07-native-metadata-reader-deferred.md) | P3 | L | deferred |
| 08 | [AI logic reconstruction (Claude API)](phase-08-ai-logic-reconstruction.md) | P1 | M | implemented, live run pending |

## Dependencies

- 00 → mọi phase khác (cần baseline).
- 01 → 02 (02 dùng address index của 01).
- 03 độc lập với 01/02 ở phía Ghidra script, nhưng đo sau 01.
- 04, 05, 06 độc lập.
- 07 chỉ làm khi Il2CppDumper/Cpp2IL fail với metadata version mới (trigger thật, không phải speculative).

## Gap đã xác nhận trong code

- `src/UnityClawer.Core/Il2Cpp/GhidraBodyIndex.cs` key theo `Type$$Method` (tên Ghidra function):
  ICF-folded methods mất body; overloads bị bỏ (ambiguous).
- `ExportDecompiledFunctions.java` đã ghi `address` vào index TSV → dữ liệu cho phase 01 đã có.
- `Il2CppScriptIndex.Methods` có `(address, name)` từ script.json; `GhidraSymbolTable.MeasureImageBase` đã đo base.

## Validation chung

- `dotnet build .\UnityClawer.slnx` sạch.
- `tests/UnityClawer.SmokeTests` pass; thêm case cho mỗi phase.
- (Project này không phải Unity project → không chạy `ProjectValidator`.)

## Findings during execution (2026-11-25)

- REA-derived assumptions that did not hold on the sample: no ICF (dump.cs: 104,288 RVAs, all distinct);
  generic instances already seeded. Not implemented, per the measure-first rule.
- jadx 1.5.5 `--mappings-path` takes Tiny/Enigma, not ProGuard → added ProGuard→Tiny v2 converter.
- Fresh-install bug: Il2CppDumper `RequireAnyKey: true` crashes after a complete dump → backend
  judged by output files; Setup-Tools.ps1 now writes `RequireAnyKey: false`.
- Re-running `Setup-Tools.ps1 -Tier core` rewrites tools.local.json without fidelity tools (pre-existing
  behavior; always pass every tier you use).

## Unresolved questions

1. Sample APK + ground truth `solitaire-sort-stack/` còn ở máy không? Path?
2. Có APK nào có ProGuard `mapping.txt` để test phase 04 không?
3. Phase 06: muốn chỉ docs, hay bọc UnityClawer thành MCP tool riêng?
