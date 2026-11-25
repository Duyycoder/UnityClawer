# Phase 07 — Native IL2CPP metadata reader (DEFERRED)

## Context links
- REA: `src/il2cpp/Il2cppMetadataFile.ts` (980 lines), `Il2cppMetadataV108.ts`, `Il2cppMetadataFormat.ts`,
  `Il2cppBinaryRegistration.ts` (1170 lines), `Il2cppBinaryImage.ts`, `Il2cppMetadataAdmission.ts`

## Overview
- Priority: P3 · Status: deferred · Effort: L
- Đọc `global-metadata.dat` + tìm CodeRegistration/MetadataRegistration trong binary trực tiếp,
  không qua Il2CppDumper/Cpp2IL.

## Trigger để làm (không làm trước)
- Gặp APK thật có metadata version mà Il2CppDumper + Cpp2IL đã pin đều fail
  (Unity 6 / metadata v31+ / v108 theo REA), VÀ không có bản upstream mới hơn sửa.

## Nếu làm — scope tối thiểu
- Chỉ phần cần để sinh `(RVA, Type$$Method, signature)` thay script.json; không thay Cpp2IL output C#.
- Port từ REA (MIT) → giữ copyright notice REA trong file header + `THIRD_PARTY_NOTICES`.
- Học admission/ceiling pattern (`Il2cppMetadataAdmission.ts`): giới hạn row count/bytes trước khi decode — input untrusted.

## Success criteria
- Trên sample: tập `(RVA, name)` khớp 100% script.json của Il2CppDumper.
