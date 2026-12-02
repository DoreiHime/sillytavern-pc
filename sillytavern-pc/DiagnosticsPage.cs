namespace SillyTavernPC;

/// <summary>独立 SSE 诊断页：不加载 ST/扩展，只验证手机浏览器能否持续收到 SSE 事件。</summary>
internal static class DiagnosticsPage
{
    public const string Html = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>SSE 诊断</title>
<style>
  html,body{margin:0;height:100%;background:#0d1017;color:#e6e9ef;
    font:14px/1.6 -apple-system,"Segoe UI","Microsoft YaHei",sans-serif}
  body{padding:16px;box-sizing:border-box}
  h1{font-size:16px;margin:0 0 12px;color:#7fd4ff}
  .row{display:flex;justify-content:space-between;padding:7px 0;border-bottom:1px solid #1b2130}
  .k{color:#8b96a8}
  .v{font-family:Consolas,monospace}
  .ok{color:#3fb950}.bad{color:#f85149}.warn{color:#d29922}
  #log{margin-top:14px;font-family:Consolas,monospace;font-size:12px;color:#9aa7bd;
    white-space:pre-wrap;max-height:45%;overflow:auto;border-top:1px solid #1b2130;padding-top:8px}
  .btn{margin-top:12px;width:100%;height:44px;border:0;border-radius:10px;background:#1f6feb;
    color:#fff;font:14px/1 -apple-system,"Segoe UI","Microsoft YaHei",sans-serif}
</style>
</head>
<body>
<h1>SSE 诊断（独立于 ST）</h1>
<div class="row"><span class="k">readyState</span><span class="v" id="rs">-</span></div>
<div class="row"><span class="k">已收事件</span><span class="v" id="cnt">0</span></div>
<div class="row"><span class="k">唯一 / 重复</span><span class="v" id="uniq">0 / 0</span></div>
<div class="row"><span class="k">缺失 / 乱序</span><span class="v" id="miss">0 / 0</span></div>
<div class="row"><span class="k">连接 / 重连</span><span class="v" id="conn">0 / 0</span></div>
<div class="row"><span class="k">服务端诊断连接</span><span class="v" id="sdiag">-</span></div>
<div class="row"><span class="k">服务端同步连接</span><span class="v" id="ssync">-</span></div>
<div class="row"><span class="k">连接 ID</span><span class="v" id="cid">-</span></div>
<div class="row"><span class="k">最后事件</span><span class="v" id="last">-</span></div>
<div class="row"><span class="k">最后 seq</span><span class="v" id="seq">-</span></div>
<div class="row"><span class="k">距上次心跳</span><span class="v" id="age">-</span></div>
<div class="row"><span class="k">页面可见</span><span class="v" id="vis">-</span></div>
<div class="row"><span class="k">构建号</span><span class="v" id="build">-</span></div>
<div class="row"><span class="k">事件 epoch</span><span class="v" id="epoch">-</span></div>
<button id="copyStats" class="btn">复制诊断 JSON</button>
<div id="log"></div>
<div id="reportOverlay" style="display:none;position:fixed;inset:0;background:rgba(0,0,0,.72);z-index:2147483647;padding:16px;box-sizing:border-box">
  <div style="background:#111722;border:1px solid #2a3242;border-radius:12px;padding:12px;height:100%;display:flex;flex-direction:column;gap:10px">
    <div style="color:#7fd4ff;font-size:14px">诊断 JSON（长按/全选复制）</div>
    <textarea id="reportBox" readonly style="flex:1;width:100%;box-sizing:border-box;background:#0b0f16;color:#e6e9ef;border:1px solid #262d3d;border-radius:8px;padding:10px;font:12px/1.4 Consolas,monospace"></textarea>
    <div style="display:flex;gap:10px">
      <button id="copyAgain" class="btn" style="margin:0;flex:1">再复制一次</button>
      <button id="downloadReport" class="btn" style="margin:0;flex:1">下载 JSON</button>
      <button id="closeReport" class="btn" style="margin:0;flex:1;background:#2a3242">关闭</button>
    </div>
  </div>
</div>
<script>
(function () {
  var root = '/__diag/sse';
  var es = null, count = 0, lastAt = 0, lastSeq = '-';
  var seen = {}, unique = 0, duplicate = 0, missing = 0, outOfOrder = 0, connections = 0, reconnects = 0;
  var maxSeq = 0;
  var connId = Math.random().toString(36).slice(2, 10);
  document.getElementById('cid').textContent = connId;
  var el = function (id) { return document.getElementById(id); };
  function log(text) {
    var line = new Date().toLocaleTimeString() + '  ' + text;
    var box = el('log');
    box.textContent = (line + '\n' + box.textContent).slice(0, 12000);
  }
  function setState() {
    el('rs').textContent = es ? ['CONNECTING', 'OPEN', 'CLOSED'][es.readyState] : 'none';
    el('rs').className = 'v ' + (es && es.readyState === 1 ? 'ok' : es && es.readyState === 2 ? 'bad' : 'warn');
    el('cnt').textContent = count;
    el('uniq').textContent = unique + ' / ' + duplicate;
    el('miss').textContent = missing + ' / ' + outOfOrder;
    el('conn').textContent = connections + ' / ' + reconnects;
    el('seq').textContent = lastSeq;
    el('vis').textContent = document.visibilityState;
    if (lastAt) el('age').textContent = Math.round((Date.now() - lastAt) / 1000) + 's';
  }
  function start() {
    es = new EventSource(root + '?cid=' + encodeURIComponent(connId));
    es.onopen = function () {
      connections++;
      if (connections > 1) reconnects++;
      log('open #' + connections);
      setState();
    };
    es.onerror = function () { log('error readyState=' + es.readyState); setState(); };
    es.onmessage = function (ev) { handle('message', ev.data); };
    es.addEventListener('hello', function (ev) { handle('hello', ev.data); });
    es.addEventListener('tick', function (ev) { handle('tick', ev.data); });
    es.addEventListener('heartbeat', function (ev) { handle('heartbeat', ev.data); });
  }
  function handle(kind, raw) {
    count++; lastAt = Date.now();
    var data = null;
    try { data = JSON.parse(raw); } catch (e) { }
    if (data && data.seq !== undefined) {
      var n = Number(data.seq);
      if (seen[n]) duplicate++; else { seen[n] = 1; unique++; }
      if (n < maxSeq) outOfOrder++;
      if (n > maxSeq) maxSeq = n;
      missing = Math.max(0, maxSeq - unique);
      lastSeq = n;
    }
    el('last').textContent = kind + (data ? ' ' + JSON.stringify(data) : '');
    if (kind === 'hello' && data && data.build) el('build').textContent = data.build;
    if (kind === 'hello' && data && data.epoch) el('epoch').textContent = data.epoch;
    log(kind + ' ' + raw.slice(0, 120));
    setState();
  }
  document.addEventListener('visibilitychange', function () {
    log('visibility=' + document.visibilityState);
    setState();
  });
  document.getElementById('copyStats').addEventListener('click', function () {
    var payload = JSON.stringify({
      connId: connId,
      build: el('build').textContent,
      epoch: el('epoch').textContent,
      serverDiag: el('sdiag').textContent,
      serverSync: el('ssync').textContent,
      readyState: es ? es.readyState : -1,
      count: count,
      unique: unique,
      duplicate: duplicate,
      missing: missing,
      outOfOrder: outOfOrder,
      connections: connections,
      reconnects: reconnects,
      lastSeq: lastSeq,
      visibility: document.visibilityState,
      userAgent: navigator.userAgent,
      at: new Date().toISOString()
    });
    window.__stDiagReport = payload;
    var box = el('reportBox');
    box.value = payload;
    el('reportOverlay').style.display = 'block';
    try { box.focus(); box.select(); } catch (e) { }
    try { document.execCommand('copy'); log('copied via execCommand'); } catch (e) { }
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(payload).then(function () { log('copied via clipboard api'); }, function () { });
    }
    log('report ready');
  });
  document.getElementById('copyAgain').addEventListener('click', function () {
    var box = el('reportBox');
    try { box.focus(); box.select(); document.execCommand('copy'); } catch (e) { }
    if (navigator.clipboard && navigator.clipboard.writeText && window.__stDiagReport) {
      navigator.clipboard.writeText(window.__stDiagReport).catch(function () { });
    }
  });
  document.getElementById('downloadReport').addEventListener('click', function () {
    try {
      var blob = new Blob([window.__stDiagReport || ''], { type: 'application/json' });
      var url = URL.createObjectURL(blob);
      var a = document.createElement('a');
      a.href = url;
      a.download = 'st-diagnostics.json';
      document.body.appendChild(a);
      a.click();
      setTimeout(function () { a.remove(); URL.revokeObjectURL(url); }, 1000);
    } catch (e) { log('download failed: ' + e); }
  });
  document.getElementById('closeReport').addEventListener('click', function () {
    el('reportOverlay').style.display = 'none';
  });
  function pollServer() {
    fetch('/__diag/connections', { cache: 'no-store' }).then(function (r) {
      return r.ok ? r.json() : null;
    }).then(function (data) {
      if (!data) return;
      el('sdiag').textContent = data.diagActive;
      el('ssync').textContent = data.syncActive;
    }).catch(function () {});
  }
  pollServer();
  setInterval(pollServer, 2000);
  setInterval(setState, 1000);
  start();
})();
</script>
</body>
</html>
""";
}
