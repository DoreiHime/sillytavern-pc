namespace SillyTavernPC;

/// <summary>
/// ST 事件级实时同步：一端追加消息时通过代理广播，另一端直接把消息插进 DOM（不整页刷新）。
/// PC 端生成，手机端原生渲染；手机发送仍走 /__pc/pending 交给 PC 生成。
/// </summary>
internal static class LiveSyncScript
{
    public static string Build(bool isPc, int port) => $$"""
(function () {
  if (window.__stLiveSync) return;
  window.__stLiveSync = true;
  var isPc = {{(isPc ? "true" : "false")}};
  var base = isPc
    ? 'http://127.0.0.1:{{port}}'
    : (window.__stLanPort
        ? (location.protocol + '//' + location.hostname + ':' + window.__stLanPort)
        : '');
  var mySrc = Math.random().toString(36).slice(2);
  var connected = false;
  var applying = false;
  var dbg = window.__stLiveDebug = window.__stLiveDebug || { sse: 0, sent: 0, applied: 0, err: '' };

  // 给设置保存打上来源标记，服务端据此区分 mobile/desktop，而不是猜 UA
  (function () {
    var nativeFetch = window.fetch ? window.fetch.bind(window) : null;
    if (!nativeFetch) return;
    var tag = isPc ? 'desktop' : 'mobile';
    window.fetch = function (input, init) {
      try {
        var url = typeof input === 'string' ? input : (input && input.url) || '';
        if (url.indexOf('/api/settings/save') !== -1) {
          init = init || {};
          var headers = new Headers(init.headers || {});
          headers.set('X-ST-Client', tag);
          init.headers = headers;
        }
      } catch (e) { }
      var pending = nativeFetch(input, init);
      try {
        pending = pending.then(function (res) {
          try {
            if (res.status === 403) {
              var u = typeof input === 'string' ? input : (input && input.url) || '';
              if (u.indexOf('/api/') !== -1) {
                res.clone().text().then(function (txt) {
                  if (txt && (txt.indexOf('CSRF') !== -1 || txt.indexOf('Forbidden') !== -1)) {
                    window.__stCsrfReloads = (window.__stCsrfReloads || 0) + 1;
                    location.reload();
                  }
                }).catch(function () {});
              }
            }
          } catch (e) { }
          return res;
        });
      } catch (e) { }
      return pending;
    };
  })();

  (function () {
    if (!window.jQuery) return;
    window.jQuery(document).ajaxError(function (event, xhr) {
      try {
        var text = String((xhr && xhr.responseText) || '');
        if (xhr && xhr.status === 403 && text.indexOf('CSRF') !== -1) {
          window.__stCsrfReloads = (window.__stCsrfReloads || 0) + 1;
          location.reload();
        }
      } catch (e) { }
    });
  })();

  function ctx() {
    try { return SillyTavern.getContext(); } catch (e) { return null; }
  }

  function emit(obj) {
    obj.src = mySrc;
    dbg.sent++;
    try {
      fetch(base + '/__sync/emit', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify(obj),
        keepalive: false
      }).catch(function () {});
    } catch (e) { }
  }

  function busy() {
    var stop = document.querySelector('#mes_stop');
    return !!(stop && stop.offsetParent !== null);
  }

  var appliedChatRev = 0;
  var SETTING_KEYS = [
    'oai_settings.temp_openai',
    'oai_settings.top_p_openai',
    'oai_settings.top_k_openai',
    'oai_settings.presence_pen_openai',
    'oai_settings.freq_pen_openai',
    'oai_settings.repetition_pen_openai'
  ];
  var settingsBaseline = {};
  function settingRoot(prefix) {
    var c = ctx();
    if (!c) return null;
    if (prefix === 'oai_settings') return c.chatCompletionSettings || null;
    if (prefix === 'power_user') return c.powerUserSettings || null;
    return window[prefix] || null;
  }
  function readSetting(path) {
    var parts = path.split('.');
    var obj = settingRoot(parts[0]);
    for (var i = 1; obj && i < parts.length; i++) { obj = obj[parts[i]]; }
    return obj;
  }
  function captureSettingsBaseline() {
    SETTING_KEYS.forEach(function (path) {
      var value = readSetting(path);
      if (value !== undefined) { settingsBaseline[path] = value; }
    });
  }
  setTimeout(captureSettingsBaseline, 3000);
  setTimeout(captureSettingsBaseline, 8000);
  function ensureToastEl() {
    var el = document.getElementById('st-lan-toast');
    if (el) return el;
    el = document.createElement('div');
    el.id = 'st-lan-toast';
    el.setAttribute('data-st-toast', '1');
    el.style.cssText = 'position:fixed;left:50%;bottom:120px;transform:translateX(-50%);background:#b35900;color:#fff;padding:9px 14px;border-radius:10px;font:13px/1.4 sans-serif;z-index:2147483647;box-shadow:0 6px 20px rgba(0,0,0,.4);display:none';
    (document.body || document.documentElement).appendChild(el);
    return el;
  }
  function conflictToast(msg) {
    try {
      var el = ensureToastEl();
      el.textContent = msg;
      el.style.display = 'block';
      window.__stConflictToasts = (window.__stConflictToasts || 0) + 1;
      clearTimeout(window.__stToastTimer);
      window.__stToastTimer = setTimeout(function () { el.style.display = 'none'; }, 3500);
    } catch (e) {
      window.__stConflictError = String(e);
    }
  }
  function notifyRendered(start, end) {
    var c = ctx();
    if (!c || !c.eventSource || !(c.eventTypes || c.event_types)) return;
    var et = c.eventTypes || c.event_types;
    var i = Math.max(0, start);
    var last = Math.min(end, c.chat.length - 1);
    function step() {
      var stop = Math.min(last, i + 20);
      for (; i <= stop; i++) {
        var m = c.chat[i];
        if (m && m.is_user) { c.eventSource.emit(et.USER_MESSAGE_RENDERED, i); }
        else { c.eventSource.emit(et.CHARACTER_MESSAGE_RENDERED, i, 'normal'); }
      }
      if (i <= last) { setTimeout(step, 0); }
    }
    step();
  }

  function applySnapshot(chatId, revision) {
    if (!revision || revision <= appliedChatRev) return;
    if (window.__stSnapshotBusy) return;
    if (document.readyState !== 'complete') {
      setTimeout(function () { applySnapshot(chatId, revision); }, 1000);
      return;
    }
    window.__stSnapshotBusy = true;
    fetch(base + '/__chat/snapshot?chatId=' + encodeURIComponent(chatId), { credentials: 'include' })
      .then(function (r) { return r.ok ? r.json() : null; })
      .then(function (snap) {
        if (!snap || !snap.messages || !snap.messages.length) return;
        var c = ctx();
        if (!c) return;
        if (c.chatId && chatId && chatId.indexOf(c.chatId) < 0) return;
        c.chat.length = 0;
        snap.messages.forEach(function (m) { c.chat.push(m); });
        appliedChatRev = revision;
        window.__stAppliedChatRev = revision;
        if (typeof c.printMessages === 'function') {
          c.printMessages();
          setTimeout(function () {
            try { notifyRendered(0, c.chat.length - 1); } catch (e) { }
          }, 1200);
        } else { location.reload(); }
      }).catch(function () {}).finally(function () { window.__stSnapshotBusy = false; });
  }

  function apply(d) {
    if (!d || d.src === mySrc) return;
    if (d.type === 'settings.changed' && d.changes) {
      window.__stLastSettingsChange = d;
      if (d.reload && isPc) {
        var stopEl = document.querySelector('#mes_stop');
        var generating = !!(stopEl && stopEl.offsetParent !== null);
        if (!generating) { setTimeout(function () { location.reload(); }, 600); }
      }
      var c0 = ctx();
      Object.keys(d.changes).forEach(function (path) {
        var remote = d.changes[path];
        var local = readSetting(path);
        var base = settingsBaseline[path];
        if (base !== undefined && local !== undefined
            && String(local) !== String(base) && String(local) !== String(remote)) {
          window.__stSettingsConflict = { revision: d.revision, path: path, local: local, remote: remote, at: Date.now() };
          conflictToast('检测到设置冲突：保留本地修改（' + path + '）');
          return;
        }

        var c0 = ctx();
        var parts = path.split('.');
        var key = parts[parts.length - 1];
        var obj = window[parts[0]];
        if (parts[0] === 'oai_settings' && c0 && c0.chatCompletionSettings) { obj = c0.chatCompletionSettings; }
        else if (parts[0] === 'power_user' && c0 && c0.powerUserSettings) { obj = c0.powerUserSettings; }
        for (var i = 1; obj && i < parts.length - 1; i++) { obj = obj[parts[i]]; }
        if (obj) {
          try { obj[key] = remote; } catch (e) {}
        }
        var input = document.getElementById(key);
        if (input && (input.type === 'range' || input.type === 'number')) {
          input.value = remote;
        }
        settingsBaseline[path] = remote;
      });
    }
    if (d.type === 'chat.committed') {
      d.at = Date.now();
      window.__stLastChatCommit = d;
      if (!isPc) { applySnapshot(d.chatId, d.revision); }
    }
    if (d.type === 'gen.start' && !isPc) { showGen(true, d.jobId); return; }
    if (d.type === 'gen.end') {
      if (!isPc) { showGen(false); }
      if (isPc && window.__stPendingChatSwitch) {
        var pendingChat = window.__stPendingChatSwitch;
        window.__stPendingChatSwitch = null;
        switchChatTo(pendingChat);
      }
      return;
    }
    if (d.type === 'gen.stop') {
      if (isPc) {
        var curJob = (window.__stJobDebug || {}).id;
        if (d.jobId && curJob && String(d.jobId) !== String(curJob)) { return; }
        try {
          var cstop = SillyTavern.getContext();
          if (cstop && typeof cstop.stopGeneration === 'function') { cstop.stopGeneration(); }
          else {
            var stopBtn2 = document.querySelector('#mes_stop');
            if (stopBtn2) { stopBtn2.click(); }
          }
        } catch (e) { }
      }
      return;
    }
    var c = ctx();
    if (!c) return;
    if (d.type === 'chat.changed' && d.chatId && d.chatId !== c.chatId) {
      if (d.at && Date.now() - d.at > 15000) return;
      if (/^\s/.test(d.chatId) || d.chatId.indexOf('????') >= 0 || d.chatId.indexOf(' - ') < 0) return;
      if (isPc) {
        var stopEl = document.querySelector('#mes_stop');
        var pcGenerating = !!(stopEl && stopEl.offsetParent !== null)
          || !!(window.__stJobDebug && window.__stJobDebug.status === 'claimed');
        if (pcGenerating) {
          window.__stPendingChatSwitch = d.chatId;
          return;
        }
      }
      switchChatTo(d.chatId);
      return;
    }
    if (d.type === 'chat.meta' && d.meta && (!d.chatId || d.chatId === c.chatId)) {
      window.__stApplyingMetaUntil = Date.now() + 2000;
      try { c.updateChatMetadata(d.meta, true); }
      catch (e) { try { c.updateChatMetadata(d.meta); } catch (e2) { } }
      try {
        var oracleState = d.meta && d.meta.catgod_oracle && d.meta.catgod_oracle.oracleState;
        if (oracleState && window.CatGodOracle && typeof window.CatGodOracle.setState === 'function') {
          window.CatGodOracle.setState(oracleState);
        }
      } catch (e) { }
      window.__stLastChatMeta = d;
      return;
    }
    if (d.type === 'settings') {
      if (busy()) return;
      var ae = document.activeElement;
      if (ae && (ae.tagName === 'TEXTAREA' || ae.tagName === 'INPUT' || ae.isContentEditable)) return;
      var now = Date.now();
      if (now - (window.__stSettingsReloadAt || 0) < 5000) return;
      window.__stSettingsReloadAt = now;
      location.reload();
      return;
    }
    if (d.type === 'refresh') {
      if (busy()) { window.__stPendingRefresh = true; return; }
      location.reload();
      return;
    }
    if (d.type !== 'message') return;
    if (d.chatId && c.chatId && d.chatId !== c.chatId) return;
    if (!d.message) return;
    applying = true;
    try {
      c.chat.push(d.message);
      var addedIndex = c.chat.length - 1;
      if (typeof c.addOneMessage === 'function') {
        c.addOneMessage(d.message, { scroll: true });
        notifyRendered(addedIndex, addedIndex);
      } else {
        location.reload();
      }
      dbg.applied++;
    } catch (e) {
      location.reload();
    } finally {
      applying = false;
    }
  }

  var lastSeq = 0;
  var es = null;
  var connecting = false;
  var myConnId = 'c-' + Math.random().toString(36).slice(2, 10);
  function connectSync() {
    if (connecting || es) return;
    connecting = true;
    var since = lastSeq > 0 ? lastSeq : -1;
    es = new EventSource(base + '/__sync/events?since=' + since + '&cid=' + encodeURIComponent(myConnId), { withCredentials: true });
    es.onopen = function () { connecting = false; connected = true; };
    es.onmessage = function (ev) {
      dbg.sse++;
      if (ev.lastEventId) {
        var n = Number(ev.lastEventId);
        if (!isNaN(n) && n > lastSeq) lastSeq = n;
      }
      try { apply(JSON.parse(ev.data)); } catch (e) { dbg.err = String(e && e.message || e); }
    };
    es.onerror = function () {
      connected = false;
      connecting = false;
      if (es) { try { es.close(); } catch (e) { } es = null; }
      setTimeout(connectSync, 1500);
    };
  }
  connectSync();

  function emitLast() {
    if (applying) return;
    var c = ctx();
    if (!c || !c.chat || !c.chat.length) return;
    emit({ type: 'message', chatId: c.chatId || '', message: c.chat[c.chat.length - 1] });
  }

  window.__stHideStop = function () { try { showGen(false); } catch (e) { } };

  function sendStop() {
    try {
      fetch(base + '/__sync/emit', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        credentials: 'include',
        body: JSON.stringify({ type: 'gen.stop', jobId: window.__stRemoteJobId || null })
      }).catch(function () { });
    } catch (err) { }
  }

  function switchChatTo(chatId) {
    var c = ctx();
    if (!c || !chatId) return;
    window.__stApplyingChatUntil = Date.now() + 3000;
    try {
      var chatName = String(chatId).split(' - ')[0];
      var chars = c.characters || [];
      var charIndex = -1;
      for (var ci = 0; ci < chars.length; ci++) {
        if (chars[ci] && chars[ci].name === chatName) { charIndex = ci; break; }
      }
      if (charIndex >= 0 && typeof c.selectCharacterById === 'function') {
        c.selectCharacterById(charIndex);
        setTimeout(function () {
          try { SillyTavern.getContext().openCharacterChat(String(chatId).replace(/\.jsonl$/i, '')); } catch (e) { }
        }, 700);
      } else if (typeof c.openCharacterChat === 'function') {
        c.openCharacterChat(String(chatId).replace(/\.jsonl$/i, ''));
      }
    } catch (e) { }
  }

  function showGen(active, jobId) {
    window.__stRemoteGenerating = !!active;
    if (active && jobId) { window.__stRemoteJobId = jobId; }
    if (isPc) { return; }
    var send = document.getElementById('send_but');
    var stop = document.getElementById('mes_stop');
    if (send) { send.style.display = active ? 'none' : ''; }
    if (stop) {
      stop.style.display = active ? 'inline-block' : 'none';
      if (active) {
        var parent = stop.parentElement;
        while (parent && parent.style && parent.style.display === 'none') {
          parent.style.display = '';
          parent = parent.parentElement;
        }
      }
    }
    var existingOverlay = document.getElementById('st-phone-stop');
    if (existingOverlay) { existingOverlay.remove(); }
    if (!active) { window.__stRemoteJobId = null; }
  }

  if (!isPc) {
    document.addEventListener('click', function (e) {
      var target = e.target;
      var stop = target && target.closest ? target.closest('#mes_stop') : null;
      if (!stop) return;
      e.preventDefault();
      e.stopImmediatePropagation();
      try {
        fetch(base + '/__sync/emit', {
          method: 'POST',
          headers: { 'Content-Type': 'application/json' },
          credentials: 'include',
          body: JSON.stringify({ type: 'gen.stop', jobId: window.__stRemoteJobId || null })
        }).catch(function () {});
      } catch (err) { }
    }, true);
  }
  if (!isPc) {
    setInterval(function () {
      try {
        fetch(base + '/__gen/state', { credentials: 'include' }).then(function (r) { return r.ok ? r.json() : null; }).then(function (s) {
          if (!s) return;
          if (s.active) { showGen(true, s.jobId); }
          else if (window.__stRemoteGenerating) { showGen(false); }
        }).catch(function () { });
      } catch (e) { }
    }, 5000);
  }

  function hook() {
    var c = ctx();
    if (!c || !c.eventSource || !(c.eventTypes || c.event_types)) return false;
    var et = c.eventTypes || c.event_types;
    if (isPc) {
      c.eventSource.on(et.MESSAGE_RECEIVED, emitLast);
      c.eventSource.on(et.USER_MESSAGE_RENDERED, emitLast);
      c.eventSource.on(et.GENERATION_STARTED, function () {
        var jid = (window.__stJobDebug || {}).id || null;
        emit({ type: 'gen.start', chatId: c.chatId || '', jobId: jid });
        try { fetch(base + '/__gen/report', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ active: true, jobId: jid }) }).catch(function () { }); } catch (e) { }
      });
      c.eventSource.on(et.GENERATION_ENDED, function () {
        emit({ type: 'gen.end', chatId: c.chatId || '' });
        try { fetch(base + '/__gen/report', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ active: false }) }).catch(function () { }); } catch (e) { }
        if (window.__stPendingRefresh) {
          window.__stPendingRefresh = false;
          setTimeout(function () { location.reload(); }, 800);
        }
      });
      c.eventSource.on(et.MESSAGE_EDITED, function () { emit({ type: 'refresh' }); });
      c.eventSource.on(et.MESSAGE_DELETED, function () { emit({ type: 'refresh' }); });
    } else {
      c.eventSource.on(et.MESSAGE_EDITED, function () { emit({ type: 'refresh' }); });
      c.eventSource.on(et.MESSAGE_DELETED, function () { emit({ type: 'refresh' }); });
    }
    c.eventSource.on(et.SETTINGS_UPDATED, function () { setTimeout(captureSettingsBaseline, 100); });
    c.eventSource.on(et.CHAT_CHANGED, function () {
      if (window.__stApplyingChatUntil && Date.now() < window.__stApplyingChatUntil) return;
      var cc = ctx();
      emit({ type: 'chat.changed', chatId: (cc && cc.chatId) || '', name: (cc && cc.name) || '', at: Date.now() });
    });
    var lastMetaSnapshot = null;
    setInterval(function () {
      var cc = ctx();
      if (!cc || !cc.chatId) return;
      var meta = cc.chatMetadata || {};
      var text;
      try { text = JSON.stringify(meta); } catch (e) { return; }
      if (lastMetaSnapshot === null) { lastMetaSnapshot = text; return; }
      if (text !== lastMetaSnapshot) {
        if (window.__stApplyingMetaUntil && Date.now() < window.__stApplyingMetaUntil) {
          lastMetaSnapshot = text;
          return;
        }
        lastMetaSnapshot = text;
        emit({ type: 'chat.meta', chatId: cc.chatId || '', meta: meta });
      }
    }, 2000);
    return true;
  }

  if (!hook()) {
    var tries = 0;
    var timer = setInterval(function () {
      if (hook() || ++tries > 60) { clearInterval(timer); }
    }, 500);
  }
})();
""";
}
