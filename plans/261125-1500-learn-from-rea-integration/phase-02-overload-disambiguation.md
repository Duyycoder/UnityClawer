# Phase 02 — Overload disambiguation via script.json signature

## Context links
- UnityClawer: `GhidraBodyIndex.cs` remarks (overloads collapse → ambiguous, bỏ)
- `Il2CppScriptIndex.cs` (đọc `ScriptMethod`: Address, Name, Signature)
- REA: `src/il2cpp/Il2cppMetadataMembers.ts` (parameters per method) — tham khảo cách gắn param ↔ method

## Overview
- Priority: P1 · Status: implemented — SignatureParameterMatcher + OverloadSource; merge gain pending Ghidra run · Depends on: phase 01
- Overload hiện bị bỏ hoàn toàn. script.json `Signature` (C prototype) có kiểu tham số theo thứ tự,
  đủ để phân biệt phần lớn overload (khác số param hoặc khác kiểu).

## Requirements
- Với key ambiguous: so declaration C# (param types từ Cpp2IL output) với từng Signature.
- Match rule (nghiêm ngặt, không đoán):
  1. Số tham số (bỏ `this` + `MethodInfo*` cuối) phải bằng nhau.
  2. Nếu vẫn >1 ứng viên: so tên kiểu đã normalize (`System_String_o*` ↔ `string`, primitive map).
  3. Còn >1 hoặc 0 → giữ ambiguous (hành vi cũ).
- Report: `OverloadsResolved`, `OverloadsStillAmbiguous`.

## Related code files
- Modify: `GhidraBodyIndex.cs`, `RecoveredBodyMerger.cs` (truyền param list của declaration)
- Create: `Il2Cpp/SignatureParameterMatcher.cs` (normalize + compare)
- Tests: smoke case `Foo(int)` vs `Foo(string)` vs `Foo(int,int)`.

## Implementation steps
1. Il2CppScriptIndex giữ Signature theo RVA.
2. Parse param types từ C prototype (split top-level commas).
3. Parse param types từ C# declaration regex hiện có (mở rộng group `params`).
4. Matcher theo rule trên; chỉ chấp nhận unique match.

## Todo
- [ ] Signature giữ trong index
- [ ] SignatureParameterMatcher
- [ ] Wire vào merger
- [ ] Smoke test + đo

## Success criteria
- AmbiguousCount giảm; 0 trường hợp gắn sai overload trên ground truth sample (spot-check toàn bộ overload đã resolve).

## Risks
- Generic params / nested types normalize sai → để ambiguous thay vì đoán (wrong body tệ hơn missing body — đúng triết lý hiện tại).
