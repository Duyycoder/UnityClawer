namespace UnityClawer.Gui;

/// <summary>
/// The single-page UI, inlined so the GUI stays a self-contained executable
/// with no static-asset deployment step.
/// </summary>
internal static class UiPage
{
	public const string Html = """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>UnityClawer</title>
<style>
  :root {
    --bg: #0f1115; --panel: #171a21; --panel-2: #1e222b; --line: #2b303b;
    --text: #e6e9ef; --muted: #99a1b3; --accent: #5aa9ff; --ok: #4ec9a0;
    --warn: #e0af68; --bad: #f07178; --mono: ui-monospace, "Cascadia Code", Consolas, monospace;
  }
  * { box-sizing: border-box; }
  body { margin: 0; background: var(--bg); color: var(--text);
         font: 14px/1.5 system-ui, "Segoe UI", sans-serif; }
  header { padding: 14px 20px; border-bottom: 1px solid var(--line);
           display: flex; align-items: center; gap: 12px; }
  header h1 { font-size: 16px; margin: 0; letter-spacing: .3px; }
  header .sub { color: var(--muted); font-size: 12px; }
  .tabs { display: flex; gap: 4px; margin-left: auto; }
  .tabs button { background: transparent; color: var(--muted); border: 1px solid transparent;
                 padding: 6px 12px; border-radius: 6px; cursor: pointer; font-size: 13px; }
  .tabs button.on { background: var(--panel-2); color: var(--text); border-color: var(--line); }
  main { padding: 18px 20px; max-width: 1400px; }
  .panel { background: var(--panel); border: 1px solid var(--line);
           border-radius: 10px; padding: 16px; margin-bottom: 16px; }
  .panel h2 { font-size: 13px; text-transform: uppercase; letter-spacing: .8px;
              color: var(--muted); margin: 0 0 12px; font-weight: 600; }
  .grid { display: grid; gap: 12px; grid-template-columns: repeat(auto-fit, minmax(260px, 1fr)); }
  label { display: block; font-size: 12px; color: var(--muted); margin-bottom: 4px; }
  input, select { width: 100%; background: var(--panel-2); color: var(--text);
                  border: 1px solid var(--line); border-radius: 6px; padding: 8px 10px;
                  font-family: var(--mono); font-size: 12px; }
  .row { display: flex; gap: 10px; align-items: center; flex-wrap: wrap; margin-top: 12px; }
  button.act { background: var(--accent); color: #06101f; border: 0; border-radius: 6px;
               padding: 9px 16px; font-weight: 600; cursor: pointer; }
  button.act.ghost { background: var(--panel-2); color: var(--text); border: 1px solid var(--line); }
  button.act:disabled { opacity: .45; cursor: not-allowed; }
  .chip { display: inline-flex; gap: 6px; align-items: center; background: var(--panel-2);
          border: 1px solid var(--line); border-radius: 20px; padding: 4px 11px;
          font-size: 12px; cursor: pointer; font-family: var(--mono); }
  .chip:hover { border-color: var(--accent); }
  .stats { display: grid; gap: 10px; grid-template-columns: repeat(auto-fit, minmax(130px, 1fr)); }
  .stat { background: var(--panel-2); border: 1px solid var(--line);
          border-radius: 8px; padding: 12px; }
  .stat b { display: block; font-size: 22px; font-family: var(--mono); }
  .stat span { color: var(--muted); font-size: 11px; text-transform: uppercase; letter-spacing: .6px; }
  pre.log { background: #0a0c10; border: 1px solid var(--line); border-radius: 8px;
            padding: 12px; height: 340px; overflow: auto; margin: 0;
            font-family: var(--mono); font-size: 11.5px; color: #c8d0dd; white-space: pre-wrap; }
  .bar { height: 8px; background: var(--panel-2); border-radius: 99px; overflow: hidden;
         border: 1px solid var(--line); }
  .bar i { display: block; height: 100%; background: linear-gradient(90deg, var(--ok), var(--accent)); }
  table { width: 100%; border-collapse: collapse; font-size: 12px; }
  th, td { text-align: left; padding: 7px 8px; border-bottom: 1px solid var(--line); }
  th { color: var(--muted); font-weight: 600; font-size: 11px; text-transform: uppercase; }
  td.mono, .mono { font-family: var(--mono); }
  .list { max-height: 300px; overflow: auto; border: 1px solid var(--line);
          border-radius: 8px; background: var(--panel-2); }
  .list div { padding: 5px 10px; border-bottom: 1px solid var(--line);
              font-family: var(--mono); font-size: 11.5px; cursor: pointer; }
  .list div:hover { background: #262b36; color: var(--accent); }
  .hide { display: none; }
  .ok { color: var(--ok); } .warn { color: var(--warn); } .bad { color: var(--bad); }
  .note { color: var(--muted); font-size: 12px; margin-top: 8px; }
  pre.code { background: #0a0c10; border: 1px solid var(--line); border-radius: 8px;
             padding: 12px; max-height: 520px; overflow: auto; font-family: var(--mono);
             font-size: 11.5px; color: #c8d0dd; margin: 10px 0 0; }
</style>
</head>
<body>
<header>
  <h1>UnityClawer</h1>
  <span class="sub">APK → code · Unity IL2CPP / Mono / DEX / native</span>
  <nav class="tabs">
    <button data-tab="run" class="on">Chạy</button>
    <button data-tab="cov">Độ lộ code</button>
    <button data-tab="browse">Xem code</button>
  </nav>
</header>

<main>
  <!-- ============ TAB: RUN ============ -->
  <section id="tab-run">
    <div class="panel">
      <h2>Nguồn phân tích</h2>
      <div id="candidates" class="row"></div>
      <div class="grid" style="margin-top:12px">
        <div>
          <label>File APK / AAB / thư mục</label>
          <input id="input" placeholder="F:\...\game.apk">
        </div>
        <div>
          <label>Thư mục xuất</label>
          <input id="output" placeholder="tự động theo tên APK">
        </div>
        <div>
          <label>Profile</label>
          <select id="profile">
            <option value="max">max — đục tối đa (chậm)</option>
            <option value="balanced">balanced</option>
            <option value="fast">fast</option>
          </select>
        </div>
        <div>
          <label>tools.json</label>
          <input id="tools" placeholder="tools.local.json">
        </div>
        <div>
          <label>Timeout mỗi backend (phút)</label>
          <input id="timeout" value="60" type="number" min="1">
        </div>
        <div>
          <label>Tiếp tục lần chạy cũ</label>
          <select id="resume">
            <option value="true">có — bỏ qua bước đã xong</option>
            <option value="false">không — chạy lại từ đầu</option>
          </select>
        </div>
        <div>
          <label>RAM cho Ghidra</label>
          <select id="ghidraheap">
            <option value="">8G — mặc định</option>
            <option value="10G">10G — máy rảnh</option>
            <option value="6G">6G</option>
            <option value="4G">4G — máy đang bận</option>
          </select>
        </div>
        <div>
          <label>Nhánh phụ (--deep)</label>
          <select id="deep">
            <option value="false">không — chỉ đục code game (khuyên dùng)</option>
            <option value="true">có — thêm SDK và DEX, tốn thêm nhiều giờ</option>
          </select>
        </div>
      </div>
      <div class="row">
        <button id="start" class="act">Bắt đầu đục code</button>
        <button id="stop" class="act ghost" disabled>Dừng</button>
        <span id="runstate" class="note"></span>
      </div>
    </div>

    <div class="panel">
      <h2>Kết quả thu được</h2>
      <div class="stats">
        <div class="stat"><b id="s-cs" class="ok">0</b><span>file C#</span></div>
        <div class="stat"><b id="s-java">0</b><span>file Java</span></div>
        <div class="stat"><b id="s-smali">0</b><span>file smali</span></div>
        <div class="stat"><b id="s-c">0</b><span>pseudo-C</span></div>
      </div>
      <pre class="log" id="log">Chưa chạy.</pre>
    </div>
  </section>

  <!-- ============ TAB: COVERAGE ============ -->
  <section id="tab-cov" class="hide">
    <div class="panel">
      <h2>Đo độ lộ code — so project gốc với code đục ra</h2>
      <div class="grid">
        <div>
          <label>Thư mục project Unity (chứa Assets)</label>
          <input id="cov-proj" placeholder="F:\...\solitaire-sort-stack\Assets">
        </div>
        <div>
          <label>Thư mục code đã phục hồi</label>
          <input id="cov-rec" placeholder="F:\...\output\...\recovered_csharp">
        </div>
      </div>
      <div class="row">
        <button id="cov-run" class="act">Đo ngay</button>
        <span id="cov-state" class="note"></span>
      </div>
    </div>

    <div id="cov-result" class="hide">
      <div class="panel">
        <h2>Kết luận</h2>
        <div class="stats">
          <div class="stat"><b id="c-pct" class="bad">0%</b><span>class bị lộ</span></div>
          <div class="stat"><b id="c-leak">0</b><span>class lộ</span></div>
          <div class="stat"><b id="c-src">0</b><span>class trong project</span></div>
          <div class="stat"><b id="c-rec">0</b><span>class đục được</span></div>
        </div>
        <div class="bar" style="margin-top:12px"><i id="c-bar" style="width:0%"></i></div>
        <p class="note">Chỉ tính code runtime (bỏ thư mục <span class="mono">Editor/</span> vì không được build vào APK). Đối chiếu theo tên type.</p>
      </div>
      <div class="panel grid">
        <div>
          <h2 class="bad">Class của bạn bị đục ra</h2>
          <div class="list" id="c-leaked"></div>
        </div>
        <div>
          <h2 class="ok">Không thấy trong output</h2>
          <div class="list" id="c-missing"></div>
        </div>
      </div>
    </div>
  </section>

  <!-- ============ TAB: BROWSE ============ -->
  <section id="tab-browse" class="hide">
    <div class="panel">
      <h2>Tìm & đọc code đã đục</h2>
      <div class="grid">
        <div>
          <label>Thư mục gốc để tìm</label>
          <input id="b-root" placeholder="F:\...\output\...\recovered_csharp">
        </div>
        <div>
          <label>Từ khoá (tên class, chuỗi, API...)</label>
          <input id="b-q" placeholder="ABTestController">
        </div>
      </div>
      <div class="row">
        <button id="b-run" class="act">Tìm</button>
        <span id="b-state" class="note"></span>
      </div>
      <div class="list" id="b-hits" style="margin-top:12px"></div>
      <pre class="code hide" id="b-code"></pre>
    </div>
  </section>
</main>

<script>
const $ = id => document.getElementById(id);
const api = async (url, opts) => (await fetch(url, opts)).json();

// ---- tabs ----
document.querySelectorAll('.tabs button').forEach(b => b.onclick = () => {
  document.querySelectorAll('.tabs button').forEach(x => x.classList.remove('on'));
  b.classList.add('on');
  ['run','cov','browse'].forEach(t =>
    $('tab-' + t).classList.toggle('hide', t !== b.dataset.tab));
});

// ---- context ----
let ctx = {};
(async () => {
  ctx = await api('/api/context');
  $('tools').value = ctx.defaultTools || '';
  const box = $('candidates');
  const items = [...(ctx.candidates || []), ...(ctx.projects || [])];
  if (!items.length) { box.innerHTML = '<span class="note">Không thấy APK nào trong workspace — nhập đường dẫn thủ công.</span>'; return; }
  items.forEach(p => {
    const chip = document.createElement('span');
    chip.className = 'chip';
    chip.textContent = p.split(/[\\/]/).pop();
    chip.title = p;
    chip.onclick = () => { $('input').value = p; };
    box.appendChild(chip);
  });
})();

// ---- run ----
$('start').onclick = async () => {
  $('start').disabled = true;
  const res = await fetch('/api/run', {
    method: 'POST', headers: { 'content-type': 'application/json' },
    body: JSON.stringify({
      input: $('input').value.trim(),
      output: $('output').value.trim(),
      profile: $('profile').value,
      tools: $('tools').value.trim(),
      resume: $('resume').value === 'true',
      deep: $('deep').value === 'true',
      ghidraHeap: $('ghidraheap').value,
      timeoutMinutes: parseInt($('timeout').value || '60', 10)
    })
  });
  const data = await res.json();
  if (!res.ok) { $('runstate').innerHTML = '<span class="bad">' + (data.error || 'Lỗi') + '</span>'; $('start').disabled = false; return; }
  $('runstate').textContent = 'Đang chạy → ' + data.output;
  if (!$('cov-rec').value) $('cov-rec').value = data.output;
  if (!$('b-root').value) $('b-root').value = data.output;
};

$('stop').onclick = () => fetch('/api/stop', { method: 'POST' });

setInterval(async () => {
  let s; try { s = await api('/api/status'); } catch { return; }
  $('start').disabled = s.running;
  $('stop').disabled = !s.running;
  if (s.log && s.log.length) {
    const el = $('log'); const bottom = el.scrollTop + el.clientHeight >= el.scrollHeight - 30;
    el.textContent = s.log.join('\n');
    if (bottom) el.scrollTop = el.scrollHeight;
  }
  $('s-cs').textContent = (s.stats?.csharp ?? 0).toLocaleString();
  $('s-java').textContent = (s.stats?.java ?? 0).toLocaleString();
  $('s-smali').textContent = (s.stats?.smali ?? 0).toLocaleString();
  $('s-c').textContent = (s.stats?.pseudoC ?? 0).toLocaleString();
  if (!s.running && s.exitCode !== null && s.exitCode !== undefined) {
    $('runstate').innerHTML = s.exitCode === 0
      ? '<span class="ok">Hoàn tất.</span>' : '<span class="warn">Kết thúc, exit ' + s.exitCode + '</span>';
  }
}, 1500);

// ---- coverage ----
$('cov-run').onclick = async () => {
  $('cov-state').textContent = 'Đang quét...';
  const url = '/api/coverage?projectDir=' + encodeURIComponent($('cov-proj').value.trim())
            + '&recoveredDir=' + encodeURIComponent($('cov-rec').value.trim());
  const r = await fetch(url); const d = await r.json();
  if (!r.ok) { $('cov-state').innerHTML = '<span class="bad">' + (d.error || 'Lỗi') + '</span>'; return; }
  $('cov-state').textContent = '';
  $('cov-result').classList.remove('hide');
  $('c-pct').textContent = d.leakedPercent + '%';
  $('c-leak').textContent = d.leakedCount.toLocaleString();
  $('c-src').textContent = d.sourceTypeCount.toLocaleString();
  $('c-rec').textContent = d.recoveredTypeCount.toLocaleString();
  $('c-bar').style.width = Math.min(d.leakedPercent, 100) + '%';
  const fill = (id, arr) => {
    const box = $(id); box.innerHTML = '';
    arr.forEach(n => { const el = document.createElement('div'); el.textContent = n;
      el.onclick = () => { $('b-q').value = n; document.querySelector('[data-tab=browse]').click(); };
      box.appendChild(el); });
  };
  fill('c-leaked', d.leakedSample);
  fill('c-missing', d.notFoundSample);
};

// ---- browse ----
$('b-run').onclick = async () => {
  $('b-state').textContent = 'Đang tìm...'; $('b-code').classList.add('hide');
  const url = '/api/search?root=' + encodeURIComponent($('b-root').value.trim())
            + '&query=' + encodeURIComponent($('b-q').value.trim());
  const r = await fetch(url); const d = await r.json();
  if (!r.ok) { $('b-state').innerHTML = '<span class="bad">' + (d.error || 'Lỗi') + '</span>'; return; }
  $('b-state').textContent = d.count + ' file khớp';
  const box = $('b-hits'); box.innerHTML = '';
  d.hits.forEach(h => {
    const el = document.createElement('div');
    el.textContent = h.file.split(/[\\/]/).slice(-3).join('/') + ':' + h.line;
    el.title = h.file;
    el.onclick = async () => {
      const t = await fetch('/api/file?path=' + encodeURIComponent(h.file));
      $('b-code').textContent = await t.text();
      $('b-code').classList.remove('hide');
    };
    box.appendChild(el);
  });
};
</script>
</body>
</html>
""";
}
