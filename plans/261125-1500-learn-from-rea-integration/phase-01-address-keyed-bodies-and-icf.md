# Phase 01 — Address-keyed Ghidra bodies + ICF folding

## Context links
- REA: `src/il2cpp/Il2cppGhidraSeeds.ts` (folded groups: one seed per address, others listed as `# folded`)
- REA: `ghidraDefaultBase` — ELF linked at 0 → Ghidra base 0x100000 (UnityClawer đã đo base, giữ cách đo)
- UnityClawer: `src/UnityClawer.Core/Il2Cpp/GhidraBodyIndex.cs`, `GhidraSymbolTable.cs`,
  `Il2CppScriptIndex.cs`, `RecoveredBodyMerger.cs`,
  `src/UnityClawer.Cli/ghidra_scripts/ExportDecompiledFunctions.java`

## Overview
- Priority: P0 · Status: dropped (ICF absent in sample; see plan.md findings) 
- IL2CPP build bật Identical Code Folding: nhiều managed method (getter/setter rỗng, wrapper,
  generic shared) cùng 1 RVA. Ghidra chỉ đặt 1 tên → hiện tại chỉ method đầu nhận body,
  method còn lại bị coi là "không có body".

## Key insights
- Exporter đã ghi `address<TAB>name<TAB>status<TAB>file` → có sẵn address cho mỗi body.
- `GhidraSymbolTable.MeasureImageBase` đã cho base Ghidra ↔ metadata → RVA = ghidraAddr − base.
- script.json: `name → RVA` (nhiều name có thể cùng RVA). Đảo lại: `RVA → [names]`.
- Body ở địa chỉ folded là **đúng** cho tất cả methods trong group (cùng machine code), nhưng
  tên `Type$$Method` trong body chỉ là của method giữ tên → cần ghi chú rõ.

## Requirements
- Functional:
  - Lookup body theo `(declaringType, method)` → các RVA từ script.json → body tại RVA.
  - Nếu RVA thuộc ICF group size > 1: vẫn gắn body, thêm comment
    `// Shared machine code (ICF) with: A$$x, B$$y` (cap danh sách, ví dụ 8 tên + "…N more").
  - Giữ hành vi cũ làm fallback khi không đo được base (return name-keyed lookup).
- Non-functional: không đổi output khi build không có ICF; file < 200 lines.

## Architecture
```
ExportDecompiledFunctions index.tsv ──► address→TranslatedBody
script.json (Il2CppScriptIndex)     ──► name→[RVA], RVA→[names]
MeasureImageBase                    ──► base
GhidraBodyIndex.Find(type, method):
   names = type$$method → RVAs → (base+RVA) → body (+ ICF peers)
```

## Related code files
- Modify: `GhidraBodyIndex.cs` (thêm address map + ICF peers), `GhidraMergeBackend.cs` (truyền base/script index),
  `RecoveredBodyMerger.cs` (emit ICF comment), `ReportModels.cs` (stats: IcfBodiesAttached)
- Create (nếu GhidraBodyIndex vượt 200 lines): `Il2Cpp/IcfGroups.cs`
- Tests: `tests/UnityClawer.SmokeTests/Program.cs` — case 2 names cùng RVA đều nhận body.

## Implementation steps
1. Parse index.tsv của exporter (đã có `ReadExportedAddresses` trong GhidraMergeBackend) → map address→file.
2. Build `RVA → names` từ `Il2CppScriptIndex.Methods`.
3. `GhidraBodyIndex.Build` nhận thêm `(base, script)`; giữ map cũ làm fallback.
4. `Find` trả `(body, peers)`; merger chèn comment ICF trước body.
5. Stats mới vào report; so với baseline.

## Todo
- [ ] Address-keyed map
- [ ] ICF peers + comment
- [ ] Fallback khi base null
- [ ] Smoke test
- [ ] Đo lại vs baseline

## Success criteria
- Số method nhận body tăng ≥ số method trong ICF groups (trừ những method Keep).
- Không method nào nhận body ở RVA khác với script.json (spot-check 20 method ngẫu nhiên với ground truth).

## Risks
- Overload: name `Type$$Method` có nhiều RVA khác nhau → vẫn ambiguous; xử lý ở phase 02, không đoán.
- Base sai → mọi body sai. Mitigation: chỉ dùng address path khi `MeasureImageBase` đã xác nhận (đã có rule agreement).

## Security
- Không có; chỉ xử lý file local.
