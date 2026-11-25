# Phase 05 — Report evidence, limitations, APK facts

## Context links
- REA: `docs/reference/mcp-contracts.md` (result = findings + evidence + limitations/unknowns)
- REA: `src/apkSignature/ApkSignatureProvider.ts`, `apkCertificateFacts.ts`
- REA: `src/android/AndroidManifestComponents.ts`
- UnityClawer: `Reporting/ReportWriter.cs`, `Models/ReportModels.cs`

## Overview
- Priority: P2 · Status: done — PackageFactsBackend, ApkSignatureFacts, ManifestFacts, LimitationAdvisor 
- REA mỗi kết luận đi kèm evidence + limitation tường minh. UnityClawer report hiện có stats
  nhưng chưa có mục "những gì KHÔNG khôi phục được và vì sao" một cách có cấu trúc.

## Requirements
- `limitations[]` trong report JSON: `{ stage, kind, count, reason, remedy }` ví dụ:
  - `ghidra/missing` → "IL2CPP field loads unresolved" → remedy "Setup-Tools -Tier fidelity".
  - `bodies/ambiguous-overload` (count từ phase 02), `bodies/icf-shared` (phase 01).
- APK facts (đọc local, không gọi network):
  - Signing scheme v1/v2/v3 có/không, cert SHA-256 fingerprint (dùng `apksigner` nếu có trong JDK pin? — verify; nếu không, đọc v1 `META-INF/*.RSA` bằng `System.Security.Cryptography.Pkcs`).
  - Manifest: package, versionCode/Name, min/target SDK, exported components (từ output apktool).
- HTML: section "Limitations" + "Package facts".

## Related code files
- Modify: `ReportModels.cs`, `ReportWriter.cs`, các backend để push limitation
- Create: `Detection/ApkSignatureFacts.cs`, `Detection/ManifestFacts.cs`

## Todo
- [ ] Limitation model + wiring
- [ ] Signature facts
- [ ] Manifest facts
- [ ] HTML sections + smoke test

## Success criteria
- Chạy thiếu Ghidra → report có limitation với remedy cụ thể.
- Report có cert fingerprint + exported components trên sample.

## Security
- Parse cert/manifest từ input untrusted → try/catch, giới hạn kích thước như ingest hiện tại (`SafePaths`).
