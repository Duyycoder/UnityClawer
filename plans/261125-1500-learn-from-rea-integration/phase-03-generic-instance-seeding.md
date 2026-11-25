# Phase 03 — Generic method instance seeding

## Context links
- REA: `src/il2cpp/Il2cppBinaryGenerics.ts`, `Il2cppGhidraSeeds.ts` (generic_instances, generic_without_seed counts)
- REA: `bridge/ghidra/ReaGhidraApplySeeds.java`
- UnityClawer: `src/UnityClawer.Cli/ghidra_scripts/ApplyIl2CppMetadata.java`, `Il2CppScriptIndex.cs`

## Overview
- Priority: P1 · Status: not needed — already seeded by ApplyIl2CppMetadata.java 
- Generic method instances (`List<Card>.Add`, ...) có code riêng (hoặc shared `__Il2CppFullySharedGenericType`).
  Nếu không được seed → Ghidra để `FUN_xxx`, call sites trong body xuất hiện dạng `func_0x...`.

## Key insights (cần verify bước 1)
- Il2CppDumper `script.json` có thể đã chứa generic instances trong `ScriptMethod` (từ genericMethodPointers)
  → nếu vậy, gap chỉ là ApplyIl2CppMetadata có seed hết chưa, và GhidraSymbolTable có name chúng chưa.

## Requirements
- Đo: bao nhiêu `func_0x...` còn lại trong merged output trỏ vào địa chỉ là generic instance.
- Seed/name đủ để các call đó thành tên đọc được.
- Report count giống REA: `generic_instances_seeded`, `generic_without_seed`.

## Implementation steps
1. Verify script.json trên sample: grep tên chứa `<`/`` ` `` hoặc `$$` generic; so với số `func_0x` còn lại.
2. Nếu thiếu trong script.json → lấy từ Il2CppDumper `stringliteral/dump` khác hoặc Cpp2IL; nếu đủ → sửa ApplyIl2CppMetadata/GhidraSymbolTable.
3. Smoke test: call tới generic instance được đặt tên.

## Todo
- [ ] Verify nguồn dữ liệu
- [ ] Seed/naming
- [ ] Count trong report
- [ ] Đo vs baseline

## Success criteria
- Số `func_0x...` còn lại trong output game/ giảm đo được.

## Risks
- Shared generic code: một địa chỉ nhiều instance → dùng cơ chế ICF peers của phase 01, không chọn bừa.
