namespace SillyTavernPC;

/// <summary>
/// DOM 同屏（rrweb）：PC 录制 DOM，手机用 Replayer 实时重放；手机操作按选择器回灌 PC。
/// </summary>
internal static class CoBrowse
{
    public static string RecorderJs(int port) => $$"""
(function () {
  if (window.__cbRecording) return;
  window.__cbRecording = true;
  var base = 'http://127.0.0.1:{{port}}';

  function start() {
    if (!window.rrweb || typeof window.rrweb.record !== 'function') {
      var s = document.createElement('script');
      s.src = base + '/__cb/lib.js';
      s.onload = start;
      s.onerror = function () { window.__cbError = 'lib load error'; };
      document.head.appendChild(s);
      return;
    }

    try {
      var queue = [];
      window.__cbQueueLen = function () { return queue.length; };
      queue.push({
        type: 4,
        data: { href: location.href, width: window.innerWidth, height: window.innerHeight },
        timestamp: Date.now()
      });
      function flush() {
        if (!queue.length) return;
        var batch = queue.splice(0, queue.length);
        fetch(base + '/__cb/record', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify(batch)
        }).catch(function () { });
      }
      setInterval(flush, 150);
      window.__cbStop = window.rrweb.record({
        emit: function (event) {
          if (!window.__cbFirstType) { window.__cbFirstType = event.type; }
          window.__cbLastType = event.type;
          window.__cbTypeCounts = window.__cbTypeCounts || {};
          window.__cbTypeCounts[event.type] = (window.__cbTypeCounts[event.type] || 0) + 1;
          queue.push(event);
          if (queue.length > 60) flush();
        },
        recordCanvas: false,
        maskAllInputs: false,
        inlineStylesheet: false,
        collectFonts: false,
        sampling: { mousemove: 200, scroll: 120, media: 400, input: 'last' }
      });
      window.__cbStarted = true;

      // 每 10 分钟重建一次录制：产生新的完整快照，回收手机端旧节点/事件内存
      setTimeout(function () {
        try { if (window.__cbStop) window.__cbStop(); } catch (e) { }
        window.__cbStop = null;
        window.__cbStarted = false;
        window.__cbRecording = false;
        start();
      }, 600000);
    } catch (err) {
      window.__cbError = String((err && err.message) || err);
    }
  }

  setTimeout(start, 3000);
})();
""";

    public static string Page => """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no">
<title>SillyTavern 同屏</title>
<style>
  html,body{margin:0;height:100%;background:#11151d;overflow:hidden}
  #wrap{position:fixed;inset:0;bottom:56px;overflow:auto;-webkit-overflow-scrolling:touch;background:#000}
  #sizer{position:relative}
  #stage{position:absolute;left:0;top:0;transform-origin:0 0}
  #bar{position:fixed;left:0;right:0;bottom:0;height:56px;display:flex;gap:5px;padding:8px;
    background:#0d1017;border-top:1px solid #1b2130;box-sizing:border-box}
  #t{flex:1;min-width:0;height:40px;border-radius:10px;border:1px solid #262d3d;background:#0b0f16;
    color:#e6e9ef;padding:0 10px;font:15px/1 sans-serif;outline:none}
  .b{height:40px;border:0;border-radius:10px;background:#1f6feb;color:#fff;font-weight:600;padding:0 11px;font-size:13px}
  .b.gray{background:#2a3446}
  #hud{position:fixed;top:6px;left:8px;z-index:9;color:#7fd4ff;font:11px/1.4 sans-serif;
    background:rgba(13,16,23,.82);padding:3px 7px;border-radius:7px;max-width:70%;overflow:hidden;white-space:nowrap}
  #back{position:fixed;top:6px;right:8px;z-index:9;color:#c9d1de;font:12px/1 sans-serif;
    background:rgba(13,16,23,.82);padding:5px 8px;border-radius:7px;text-decoration:none}
  #pick{position:fixed;left:8px;right:8px;bottom:64px;max-height:55%;overflow:auto;z-index:20;
    background:#0d1017;border:1px solid #262d3d;border-radius:12px;padding:6px;display:none}
  #pick .o{padding:11px 10px;border-radius:8px;color:#e6e9ef;font:14px/1.2 sans-serif}
  #pick .o:active{background:#1f6feb}
  #pick .t{color:#8b96a8;font:11px/1 sans-serif;padding:4px 8px}
  #boot{position:fixed;inset:0;display:flex;align-items:center;justify-content:center;z-index:30;
    background:rgba(8,10,14,.92);color:#7fd4ff;font:15px/1.5 sans-serif;text-align:center;padding:24px}
  #boot .s{display:block;margin-top:10px;color:#8b96a8;font-size:12px}
</style>
</head>
<body>
<div id="hud">同屏连接中…</div>
<div id="boot">正在同步画面…<span class="s">首次需要传输完整页面，请稍候</span></div>
<a id="back" href="/">返回</a>
<div id="wrap"><div id="sizer"><div id="stage"></div></div></div>
<div id="pick"></div>
<div id="bar">
  <input id="t" placeholder="点输入框后在这里打字">
  <button class="b gray" id="enter">回车</button>
  <button class="b gray" id="bs">⌫</button>
  <button class="b gray" id="pan">✥</button>
  <button class="b gray" id="zo">＋</button>
  <button class="b gray" id="zi">－</button>
  <button class="b" id="reload">刷新</button>
</div>
<script src="/__cb/lib.js"></script>
<script>
(function () {
  var wrap = document.getElementById('wrap');
  var sizer = document.getElementById('sizer');
  var stage = document.getElementById('stage');
  var hud = document.getElementById('hud');
  var replayer = null;
  var meta = null;
  var lastMeta = null;
  var pcWidth = 1945, pcHeight = 1133;
  var eventCount = 0, castCount = 0, sentCount = 0, lastErr = '';
  var buffered = [];
  var zoom = 1.6;
  var panMode = false;
  var targetSel = null;
  var BASE = 'http://127.0.0.1:8001';

  function post(obj) {
    sentCount++;
    return fetch('/__cb/input', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(obj)
    }).catch(function () { });
  }

  function fit() {
    var s = Math.min(wrap.clientWidth / pcWidth, wrap.clientHeight / pcHeight) * zoom;
    sizer.style.width = Math.round(pcWidth * s) + 'px';
    sizer.style.height = Math.round(pcHeight * s) + 'px';
    stage.style.transform = 'scale(' + s + ')';
    stage.style.width = pcWidth + 'px';
    stage.style.height = pcHeight + 'px';
  }
  window.addEventListener('resize', fit);
  window.addEventListener('orientationchange', function () { setTimeout(fit, 300); });
  try {
    if (typeof ResizeObserver !== 'undefined') {
      new ResizeObserver(function () { fit(); }).observe(wrap);
    }
  } catch (e) { }

  function fix(value) {
    if (typeof value === 'string') {
      return value.indexOf(BASE) >= 0 ? value.split(BASE).join('') : value;
    }
    if (Array.isArray(value)) {
      for (var i = 0; i < value.length; i++) value[i] = fix(value[i]);
      return value;
    }
    if (value && typeof value === 'object') {
      for (var k in value) {
        if (Object.prototype.hasOwnProperty.call(value, k)) value[k] = fix(value[k]);
      }
    }
    return value;
  }

  function selectorOf(el) {
    if (!el || el.nodeType !== 1) return null;
    var parts = [];
    while (el && el.nodeType === 1 && el.tagName.toLowerCase() !== 'html') {
      var tag = el.tagName.toLowerCase();
      if (el.id) { parts.unshift(tag + '#' + CSS.escape(el.id)); break; }
      var idx = 1, sib = el;
      while ((sib = sib.previousElementSibling)) { if (sib.tagName === el.tagName) idx++; }
      parts.unshift(tag + ':nth-of-type(' + idx + ')');
      el = el.parentElement;
    }
    return parts.join('>');
  }

  function bindDoc(doc, isIframe) {
    if (!doc || doc.__cbBound) return;
    doc.__cbBound = true;
    try {
      doc.documentElement.style.touchAction = 'none';
      if (doc.body) doc.body.style.touchAction = 'none';
    } catch (e) { }

    var pointers = {};
    var pointerCount = 0;
    var downX = 0, downY = 0, moved = false, downSel = null, dragging = null;

    function elAt(x, y) {
      if (isIframe) return doc.elementFromPoint(x, y);
      var el = document.elementFromPoint(x, y);
      while (el && el !== stage && !stage.contains(el)) el = el.parentElement;
      return el === stage ? null : el;
    }

    doc.addEventListener('pointerdown', function (e) {
      try { e.target.setPointerCapture && e.target.setPointerCapture(e.pointerId); } catch (x) { }
      pointers[e.pointerId] = { x: e.clientX, y: e.clientY };
      pointerCount++;
      downX = e.clientX; downY = e.clientY; moved = false; downSel = null; dragging = null;
      if (pointerCount >= 2) return;
      var el = elAt(e.clientX, e.clientY);
      if (!el) return;
      var range = el.closest ? el.closest('input[type="range"]') : null;
      if (range) {
        downSel = selectorOf(range);
        dragging = 'slider';
        post({ op: 'press', sel: downSel });
        return;
      }
      var target = el.closest ? el.closest('input,textarea,select,[contenteditable="true"],button,a') : el;
      downSel = selectorOf(target || el);
    }, true);

    doc.addEventListener('pointermove', function (e) {
      var prev = pointers[e.pointerId];
      if (!prev) return;
      var dx = e.clientX - prev.x, dy = e.clientY - prev.y;
      pointers[e.pointerId] = { x: e.clientX, y: e.clientY };
      if (pointerCount >= 2) {
        wrap.scrollLeft -= dx;
        wrap.scrollTop -= dy;
        return;
      }
      if (Math.abs(e.clientX - downX) > 12 || Math.abs(e.clientY - downY) > 12) moved = true;
      if (dragging === 'slider') {
        post({ op: 'dragmove', dx: dx, dy: dy });
        return;
      }
      if (panMode) {
        wrap.scrollLeft -= dx;
        wrap.scrollTop -= dy;
        return;
      }
      if (moved && downSel) {
        post({ op: 'wheel', sel: downSel, dy: dy * 2 });
        downY = e.clientY;
      }
    }, true);

    doc.addEventListener('pointerup', function (e) {
      delete pointers[e.pointerId];
      pointerCount = Math.max(0, pointerCount - 1);
      if (dragging === 'slider') {
        dragging = null;
        post({ op: 'release' });
        return;
      }
      if (moved) return;
      var el = elAt(e.clientX, e.clientY);
      if (!el) return;

      if (el.tagName === 'SELECT') {
        requestOptions(el, selectorOf(el));
        return;
      }

      var input = el.closest ? el.closest('input,textarea,[contenteditable="true"]') : null;
      var sel = selectorOf(input || el);
      if (!sel) return;
      targetSel = sel;
      if (input) {
        post({ op: 'focus', sel: sel });
        hud.textContent = '输入目标：' + sel.slice(0, 42);
        return;
      }
      post({ op: 'click', sel: sel });
    }, true);

    doc.addEventListener('wheel', function (e) {
      var el = elAt(e.clientX, e.clientY);
      var sel = selectorOf(el);
      if (!sel) return;
      e.preventDefault();
      post({ op: 'wheel', sel: sel, dy: e.deltaY });
    }, { capture: true, passive: false });
  }

  var pick = document.getElementById('pick');
  function fixIframeBase() {
    try {
      var f = replayer && replayer.iframe;
      if (!f) return;
      var doc = f.contentDocument;
      if (!doc || !doc.head) return;
      if (!doc.querySelector('base')) {
        var b = doc.createElement('base');
        b.href = location.origin + '/';
        doc.head.insertBefore(b, doc.head.firstChild);
      }
      var links = doc.querySelectorAll('link[rel="stylesheet"]');
      for (var i = 0; i < links.length; i++) {
        var h = links[i].getAttribute('href');
        if (h) links[i].setAttribute('href', h);
      }
      var imgs = doc.querySelectorAll('img[src]');
      for (var j = 0; j < imgs.length; j++) {
        var s = imgs[j].getAttribute('src');
        if (s && s.charAt(0) === '/') imgs[j].setAttribute('src', s);
      }
    } catch (e) { lastErr = 'base:' + e.message; }
  }
  function showPicker(selEl, sel) {
    pick.innerHTML = '';
    var title = document.createElement('div');
    title.className = 't';
    title.textContent = '选择';
    pick.appendChild(title);
    var opts = selEl && selEl.options ? selEl.options : [];
    for (var i = 0; i < opts.length; i++) {
      (function (opt) {
        var row = document.createElement('div');
        row.className = 'o';
        row.textContent = opt.textContent || opt.value;
        row.addEventListener('click', function () {
          post({ op: 'select', sel: sel, value: opt.value });
          pick.style.display = 'none';
        });
        pick.appendChild(row);
      })(opts[i]);
    }
    pick.style.display = opts.length ? 'block' : 'none';
  }

  function bind() {
    if (!replayer) return;
    var iframeDoc = null;
    try { iframeDoc = replayer.iframe && replayer.iframe.contentDocument; } catch (e) { }
    if (iframeDoc) {
      bindDoc(iframeDoc, true);
      hud.title = 'iframe';
    } else {
      bindDoc(document, false);
      hud.title = 'dom';
    }
  }

  function initPlayer(initial) {
    var boot = document.getElementById('boot');
    if (boot) boot.style.display = 'none';
    replayer = new rrweb.Replayer(initial, {
      root: stage,
      liveMode: true,
      showDebug: false,
      skipInactive: false,
      mouseTail: false,
      speed: 1
    });
    if (typeof replayer.startLive === 'function') {
      try { replayer.startLive(Date.now()); } catch (e) { lastErr = 'startLive:' + e.message; }
    }
    try { meta = replayer.getMetaData ? replayer.getMetaData() : null; } catch (e) { }
    try { if (typeof replayer.enableInteract === 'function') replayer.enableInteract(); } catch (e) { }
    try {
      if (typeof replayer.on === 'function') {
        replayer.on('event-cast', function () { castCount++; });
      }
    } catch (e) { }
    setTimeout(bind, 300);
    setTimeout(bind, 1500);
    setTimeout(bind, 4000);
    setTimeout(fixIframeBase, 500);
    setTimeout(fixIframeBase, 2500);
  }

  function feed(e) {
    e = fix(e);
    if (e.type === 4 && e.data && e.data.width) {
      pcWidth = e.data.width; pcHeight = e.data.height;
      lastMeta = e;
    }

    // PC 页面重新加载会产生新的完整快照：重建播放器，避免旧节点错位
    if (e.type === 2 && replayer) {
      try { if (typeof replayer.destroy === 'function') replayer.destroy(); } catch (x) { }
      try { stage.innerHTML = ''; } catch (x) { }
      replayer = null;
      castCount = 0;
      var m2 = lastMeta || { type: 4, data: { href: '', width: pcWidth, height: pcHeight }, timestamp: e.timestamp };
      lastMeta = m2;
      initPlayer([m2, e]);
      fit();
      return;
    }

    if (!replayer) {
      buffered.push(e);
      if (e.type === 2) {
        var metaEv = null, snap = null;
        for (var i = 0; i < buffered.length; i++) {
          if (buffered[i].type === 4 && !metaEv) metaEv = buffered[i];
          if (buffered[i].type === 2) { snap = buffered[i]; break; }
        }
        if (!snap) return;
        if (!metaEv) metaEv = { type: 4, data: { href: '', width: pcWidth, height: pcHeight }, timestamp: snap.timestamp };
        fit();
        initPlayer([metaEv, snap]);
        var start = buffered.indexOf(snap);
        for (var j = start + 1; j < buffered.length; j++) {
          try { replayer.addEvent(buffered[j]); } catch (x) { lastErr = String(x.message || x); }
        }
        buffered = [];
        fit();
      }
      return;
    }

    try { replayer.addEvent(e); } catch (x) { lastErr = String(x.message || x); }
    if (meta && meta.width) { pcWidth = meta.width; pcHeight = meta.height; }
  }

  var nogzip = location.search.indexOf('nogzip=1') >= 0;

  var es = new EventSource('/__cb/events?since=0' + (nogzip ? '&nogzip=1' : ''));
  es.onopen = function () { hud.textContent = '同屏已连接'; };
  es.onerror = function () {
    hud.textContent = '连接断开，重新同步…';
    var boot = document.getElementById('boot');
    if (boot && !replayer) boot.style.display = 'flex';
    try { es.close(); } catch (e) { }
    setTimeout(function () { location.reload(); }, 1500);
  };
  es.onmessage = function (ev) {
    var e;
    try { e = JSON.parse(ev.data); } catch (x) { return; }
    eventCount++;
    feed(e);
    hud.textContent = '同屏 ' + eventCount + ' · 播 ' + castCount + ' · 发 ' + sentCount + ' · ' + pcWidth + 'x' + pcHeight + (lastErr ? ' · ' + lastErr : '');
  };

  var inputTimer = 0;
  document.getElementById('t').addEventListener('input', function () {
    if (!targetSel) return;
    var text = this.value;
    clearTimeout(inputTimer);
    inputTimer = setTimeout(function () {
      post({ op: 'value', sel: targetSel, text: text });
    }, 60);
  });

  document.getElementById('enter').addEventListener('click', function () {
    post({ op: 'key', key: 'Enter' });
  });

  document.getElementById('bs').addEventListener('click', function () {
    post({ op: 'key', key: 'Backspace' });
  });

  function requestOptions(el, sel) {
    fetch('/__cb/input', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ op: 'options', sel: sel })
    }).then(function (r) { return r.json(); }).then(function (j) {
      if (j && j.ok && j.list && j.list.length) {
        showPickerList(j.list, sel);
      } else {
        showPicker(el, sel);
      }
    }).catch(function () { showPicker(el, sel); });
  }

  function showPickerList(list, sel) {
    pick.innerHTML = '';
    var title = document.createElement('div');
    title.className = 't';
    title.textContent = '选择';
    pick.appendChild(title);
    for (var i = 0; i < list.length; i++) {
      (function (item) {
        var row = document.createElement('div');
        row.className = 'o';
        row.textContent = item.t || item.v || '(空)';
        row.addEventListener('click', function () {
          post({ op: 'select', sel: sel, value: item.v });
          pick.style.display = 'none';
        });
        pick.appendChild(row);
      })(list[i]);
    }
    pick.style.display = 'block';
  }

  document.getElementById('pan').addEventListener('click', function () {
    panMode = !panMode;
    this.style.background = panMode ? '#1f6feb' : '';
    hud.title = panMode ? 'pan' : 'scroll';
  });
  document.getElementById('zi').addEventListener('click', function () { zoom = Math.max(0.5, zoom / 1.3); fit(); });
  document.getElementById('reload').addEventListener('click', function () { location.reload(); });

  // 某些浏览器不支持 EventSource 的 gzip 流：6 秒内没有任何事件就退回未压缩
  if (!nogzip) {
    setTimeout(function () {
      if (eventCount === 0) {
        location.replace('/__cb?nogzip=1');
      }
    }, 6000);
  }
})();
</script>
</body>
</html>
""";
}
