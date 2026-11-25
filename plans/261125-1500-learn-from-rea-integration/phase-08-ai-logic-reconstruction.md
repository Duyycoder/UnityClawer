# Phase 08 — AI logic reconstruction (Claude API)

## Overview
- Priority: P1 · Status: implemented (offline-verified); live run + ground-truth measurement pending API key
- Sau pipeline, các method còn body từ machine code (Ghidra pseudo-C / placeholder Cpp2IL) được
  gửi cho Claude để viết lại thành C# idiomatic. Non-destructive: ghi ra bản copy `game-ai/`.

## Design (as built)
- Command riêng `unityclawer ai-rewrite <output>/project/game [-o dir] [--model] [--max-files] [--concurrency]`
  — không nằm trong `rip`: tốn tiền mỗi file, cần chạy lại với model/prompt khác mà không re-decompile.
- Target = chỉ method `RecoveredBodyMerger` đã flag (comment marker ngay trên declaration).
  Method Cpp2IL recover sạch không bao giờ bị đụng.
- Đơn vị request = 1 file (class context đầy đủ: fields, method khác) + companion `.decompiled.txt`.
- Structured output (JSON schema): `{methods:[{declaration, body, confidence, notes}]}`.
- Model mặc định `claude-opus-5-5`, effort `high`, server-side refusal fallback (`fallbacks: default`).
- Verify cơ học trước khi nhận body:
  1. Declaration phải khớp chính xác một declaration đã flag (model không sửa được signature).
  2. Body phải là 1 block `{ }` parse được bằng Roslyn.
  3. Cả file sau splice không được tăng số syntax error → nếu tăng, bỏ hết rewrite của file đó.
- Mỗi body nhận vào có comment `// AI-reconstructed ... (confidence: X) ... behaviour is unverified`.
- Cache `.ai-cache/<sha256(model|promptVersion|message)>.json` → chạy lại chỉ trả tiền phần chưa hỏi.
- Lỗi auth → dừng ngay (không spam request). File quá lớn (>400K chars) → skip, ghi report.
- Report: `game-ai/ai-rewrite-report.json` (files, methods rewritten/rejected, tokens, problems).

## Files
- Create: `src/UnityClawer.Core/AiRewrite/{AiRewriteTargets,MethodBodySplicer,AiRewritePrompt,ClaudeMethodRewriter,AiRewriteRunner}.cs`
- Create: `src/UnityClawer.Cli/AiRewriteCommand.cs`; Modify: `src/UnityClawer.Cli/Program.cs` (dispatch + help)
- Modify: `src/UnityClawer.Core/UnityClawer.Core.csproj` (+ `Anthropic` 13.14.0, `Microsoft.CodeAnalysis.CSharp` 5.12.0)
- Test: `tests/UnityClawer.SmokeTests/AiRewriteSmokeTests.cs`

## Todo
- [x] Target detection + splicer + Roslyn validation
- [x] Claude client (structured output, fallback, refusal/max_tokens handling)
- [x] Runner: copy tree, cache, concurrency, report
- [x] CLI command + help
- [x] Smoke tests (offline) PASS; no-key run fails fast with clear message
- [ ] Live run trên sample `solitaire-sort-stack` APK output với `--max-files 20`
- [ ] Đo vs ground truth: so method AI viết với source gốc (đúng / sai / một phần) trên ~50 method
- [ ] Quyết định có nhúng vào `rip --ai` / GUI không, dựa trên số đo

## Success criteria
- ≥ 70% method AI-reconstructed khớp logic source gốc trên sample (đánh giá tay/LLM-judge có rubric).
- 0 method bị đổi signature (đảm bảo bằng thiết kế).

## Risks
- Hallucination: model viết code hợp lý nhưng sai → comment cảnh báo, companion giữ nguyên, đo ground truth.
- Cost: ~vài nghìn file/game. Dùng `--max-files` thử trước; Batch API (−50%) là follow-up nếu dùng nhiều.
- Brace trong string/comment của body cũ → file-level parse check chặn (có test).

## Security / data
- Code giải mã được upload lên Anthropic API → chỉ dùng với APK có quyền phân tích (ghi trong help).
- API key lấy từ env / `ant auth`, không lưu vào output.
