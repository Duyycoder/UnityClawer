# Phase 04 — Android Java side: ProGuard mapping + JNI libs

## Context links
- REA: `src/android/AndroidMappingFile.ts`, `src/android/AndroidJniLibraries.ts`, `src/android/JadxConfiguration.ts`
- UnityClawer: `src/UnityClawer.Core/Backends/JadxBackend.cs`, `JvmFallbackBackend.cs`, `Detection/ArtifactClassifier.cs`

## Overview
- Priority: P2 · Status: done — ProguardMappingConverter (Tiny v2) + --mapping; JniLibraryInventory 
- Unity APK thường kèm SDK Java (ads, IAP, analytics) bị R8 obfuscate. Nếu user có `mapping.txt`
  (build của chính họ — use case authorized) thì jadx deobfuscate được bằng `--mappings-path`.
- JNI inventory: liệt kê `.so` theo ABI + exported `Java_*` symbols → biết native bridge nào gọi từ Java.

## Requirements
- CLI option `--mapping <path>` → truyền `--mappings-path` cho jadx (verify flag với jadx version đã pin).
- Inventory JNI: mỗi `.so`: ABI, size, sha256 (đã có), số `Java_*` exports, `JNI_OnLoad` có/không.
  Dùng `ElfImage.cs` sẵn có để đọc dynsym (mở rộng nếu chưa đọc dynsym).
- Ghi vào report JSON + HTML.

## Related code files
- Modify: `JadxBackend.cs`, `Models/AnalysisOptions.cs`, `UnityClawer.Cli/Program.cs`, `Il2Cpp/ElfImage.cs`
- Create: `Detection/JniLibraryInventory.cs`
- GUI: `UnityClawer.Gui/UiPage.cs` thêm field mapping (optional, cùng pattern các option khác)

## Todo
- [ ] Verify jadx mapping flag
- [ ] `--mapping` option
- [ ] JNI inventory
- [ ] Report + smoke test

## Success criteria
- Có mapping → tên class SDK trong output jadx là tên gốc.
- Report liệt kê `libil2cpp.so`, `libunity.so`, `libmain.so` + SDK `.so` với số JNI exports.

## Risks
- Mapping không khớp build → jadx vẫn chạy, cảnh báo trong report.
