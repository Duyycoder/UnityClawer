# Phase 00 — Baseline metrics

## Overview
- Priority: P0 · Status: pending
- Ghi lại số liệu hiện tại để mọi phase sau so sánh được.

## Requirements
- Chạy `rip` trên sample IL2CPP APK, lưu report JSON làm baseline.
- Metric cần thu (đã có hoặc thêm vào stats nếu thiếu):
  - `BodyMergeStatistics`: MethodsExamined, MethodsAlreadyClean, bodies merged, missing.
  - `GhidraBodyIndex.Count`, `AmbiguousCount`.
  - Số method trong script.json có RVA trùng nhau (ICF groups, group size).
  - Số Ghidra function export `ok/failed`.
  - Phía Java: số class jadx.

## Related code files
- Read: `src/UnityClawer.Core/Il2Cpp/RecoveredBodyMerger.cs`, `GhidraBodyIndex.cs`, `Il2CppScriptIndex.cs`
- Modify (nếu thiếu metric): `src/UnityClawer.Core/Models/ReportModels.cs`, `Reporting/ReportWriter.cs`

## Implementation steps
1. Build Release; chạy `rip <sample.apk>` (resume dùng ghidra-project có sẵn nếu được).
2. Viết script nhỏ (scratchpad, không commit) đếm ICF groups trong `script.json`:
   group `ScriptMethod` theo `Address`, đếm group size > 1.
3. Lưu `plans/261125-1500-learn-from-rea-integration/reports/baseline.md` (bảng số).

## Todo
- [ ] Build + rip sample
- [ ] Đếm ICF groups
- [ ] Ghi baseline.md

## Success criteria
- baseline.md có đủ số liệu trên, tái lập được bằng lệnh ghi kèm.

## Risks
- Ghidra run lâu (chục phút+) → dùng saved project (`work/ghidra-projects`) nếu đã có.
