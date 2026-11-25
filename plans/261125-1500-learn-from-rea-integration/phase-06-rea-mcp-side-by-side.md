# Phase 06 — REA side-by-side via MCP (docs only)

## Context links
- REA: README "Connect your agent (MCP)", `docs/getting-started/installation.md`, `docs/getting-started/cli.md`
- REA skill: `.agents/skills/reverse-engineer-anything/references/android-applications.md`

## Overview
- Priority: P3 · Status: blocked — REA requires Node >= 24.22.1 
- Không code. Hướng dẫn dùng REA để điều tra tiếp trên output UnityClawer:
  - REA Ghidra provider mở `libil2cpp.so` (dùng Ghidra mà UnityClawer đã tải về `tools/`).
  - REA `inspect_il2cpp_metadata` đối chiếu chéo với Il2CppDumper (cross-check khi có nghi ngờ).
  - REA jadx/apktool provider cho phần Java.

## Requirements
- README section ngắn "Using with REA": `npx rea-agents setup` (chạy ngoài repo), trỏ Ghidra path
  từ `tools.local.json`, ví dụ prompt cho agent.
- Không thêm REA vào `tools.requirements.json` (Node toolchain khác, YAGNI).

## Todo
- [ ] Thử REA với Ghidra từ `tools/` trên sample (verify thật trước khi viết docs)
- [ ] README section

## Success criteria
- Làm theo README từ máy sạch → agent gọi được REA trên `libil2cpp.so` của sample.

## Open question
- Có muốn bọc UnityClawer thành MCP tool (`rip`, `report`) không? Nếu có → phase riêng.
