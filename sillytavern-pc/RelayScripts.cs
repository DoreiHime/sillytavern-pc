namespace SillyTavernPC;

/// <summary>
/// 手机发送 -> PC 生成 的转发脚本。
/// Phone：拦截发送按钮，把文本提交到持久化任务队列；本机不生成，锁屏也不影响 PC。
/// Pc：轮询任务队列，领取后填入输入框并点击发送，等生成结束后回报完成。
/// </summary>
internal static class RelayScripts
{
    public static string Phone => """
(function () {
  if (window.__stPhoneRelay) return;
  window.__stPhoneRelay = true;
  var busy = false;
  var busySince = 0;

  function toast(msg) {
    var d = document.createElement('div');
    d.textContent = msg;
    d.style.cssText = 'position:fixed;left:50%;bottom:96px;transform:translateX(-50%);background:#1f6feb;color:#fff;padding:8px 14px;border-radius:10px;font:14px/1.4 sans-serif;z-index:2147483647;box-shadow:0 6px 20px rgba(0,0,0,.35)';
    document.body.appendChild(d);
    setTimeout(function () { d.remove(); }, 2600);
  }

  var lanPort = window.__stLanPort || 0;
  var base = lanPort ? (location.protocol + '//' + location.hostname + ':' + lanPort) : '';

  var jobCards = {};
  function statusText(status) {
    if (status === 'pending') return '排队中';
    if (status === 'claimed') return '电脑已接单';
    if (status === 'committing') return '提交中';
    if (status === 'completed') return '完成';
    if (status === 'failed') return '失败';
    if (status === 'cancelled') return '已取消';
    return status;
  }

  function markJob(id, status) {
    var el = document.getElementById('st-job-status');
    if (!el) {
      el = document.createElement('div');
      el.id = 'st-job-status';
      el.setAttribute('data-st-job-id', '');
      el.setAttribute('data-st-job-state', '');
      el.style.cssText = 'position:fixed;left:12px;bottom:calc(70px + env(safe-area-inset-bottom,0px));z-index:2147483645;padding:6px 10px;border-radius:9px;background:#161b26;color:#c9d4e6;border:1px solid #2a3242;font:12px/1.3 sans-serif;display:none';
      (document.body || document.documentElement).appendChild(el);
    }
    el.setAttribute('data-st-job-id', String(id));
    el.setAttribute('data-st-job-state', status);
    el.textContent = '任务 #' + id + '：' + statusText(status);
    el.style.display = 'block';
  }

  function ensureCard(id, text) {
    markJob(id, 'pending');
    if (jobCards[id]) return jobCards[id];
    var el = document.createElement('div');
    el.setAttribute('data-st-job', String(id));
    el.style.cssText = 'position:fixed;left:12px;right:12px;bottom:calc(12px + env(safe-area-inset-bottom,0px));z-index:2147483646;display:flex;align-items:center;gap:10px;padding:10px 12px;border-radius:12px;background:#161b26;color:#e6e9ef;border:1px solid #2a3242;font:13px/1.35 sans-serif;box-shadow:0 8px 24px rgba(0,0,0,.45)';
    var label = document.createElement('span');
    label.style.cssText = 'flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap';
    label.textContent = '#' + id + ' 排队中';
    var cancel = document.createElement('button');
    cancel.textContent = '取消';
    cancel.style.cssText = 'flex:0 0 auto;border:0;border-radius:8px;padding:6px 10px;background:#2a3242;color:#e6e9ef;font:12px/1 sans-serif';
    cancel.addEventListener('click', function () {
      cancel.disabled = true;
      label.textContent = '#' + id + ' 取消中';
      fetch(base + '/__jobs/' + encodeURIComponent(id) + '/cancel', { method: 'POST', credentials: 'include' })
        .catch(function () {});
    });
    el.appendChild(label);
    el.appendChild(cancel);
    document.body.appendChild(el);
    jobCards[id] = { el: el, label: label, cancel: cancel };
    return jobCards[id];
  }

  function watch(id) {
    var card = ensureCard(id);
    var tries = 0;
    var timer = setInterval(function () {
      tries++;
      if (tries > 90) { clearInterval(timer); return; }
      fetch(base + '/__jobs/status/' + encodeURIComponent(id), { credentials: 'include' })
        .then(function (r) { return r.ok ? r.json() : null; })
        .then(function (job) {
          if (!job) return;
          card.label.textContent = '#' + id + ' ' + statusText(job.status);
          markJob(id, job.status);
          if (job.status === 'completed' || job.status === 'failed' || job.status === 'cancelled') {
            clearInterval(timer);
            card.cancel.remove();
            try { if (window.__stHideStop) { window.__stHideStop(); } } catch (e) { }
            setTimeout(function () { card.el.remove(); delete jobCards[id]; }, 8000);
          }
        }).catch(function () {});
    }, 2000);
  }

  document.addEventListener('click', function (e) {
    if (window.__stSkipNewChatGuard) return;
    var newChatBtn = e.target && e.target.closest ? e.target.closest('#option_start_new_chat') : null;
    if (!newChatBtn) return;
    var gctx = SillyTavern.getContext();
    if (gctx && gctx.characterId !== undefined && gctx.characterId !== null) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    var chars = (gctx && gctx.characters) || [];
    var pick = -1;
    for (var gi = 0; gi < chars.length; gi++) {
      if (chars[gi] && chars[gi].name && chars[gi].name !== 'Assistant') { pick = gi; break; }
    }
    if (pick < 0 && chars.length > 0) pick = 0;
    if (pick < 0) { toast('请先在角色卡里选择一个角色'); return; }
    try { SillyTavern.getContext().selectCharacterById(pick); } catch (err) { }
    setTimeout(function () {
      import('/script.js').then(function (m) {
        if (m && typeof m.doNewChat === 'function') {
          m.doNewChat({ deleteCurrentChat: false }).catch(function () { toast('开新聊天失败，请重试'); });
        } else {
          window.__stSkipNewChatGuard = true;
          var again = document.querySelector('#option_start_new_chat');
          if (again) again.click();
          setTimeout(function () { window.__stSkipNewChatGuard = false; }, 1500);
        }
      }).catch(function () { toast('开新聊天失败，请重试'); });
    }, 900);
  }, true);

  async function ensureChatId() {
    try {
      var c = SillyTavern.getContext();
      if (c && c.chatId) return String(c.chatId);
      if (c && typeof c.saveChat === 'function') {
        await c.saveChat();
        c = SillyTavern.getContext();
        return c && c.chatId ? String(c.chatId) : '';
      }
    } catch (e) { }
    return '';
  }

  function submitSwipe(op) {
    var all = document.querySelectorAll('#chat .mes');
    if (!all.length) { toast('没有可切换的消息'); return; }
    var lastAll = all[all.length - 1];
    if (lastAll.getAttribute('is_user') === 'true') {
      toast('最后一条是用户消息，无法 swipe');
      return;
    }
    var last = lastAll;
    var mesid = String(last.getAttribute('mesid') || '');
    if (!mesid) { toast('找不到消息编号'); return; }
    var presetEl = document.querySelector('#settings_preset_openai');
    var preset = presetEl ? String(presetEl.value || '') : '';
    var key = 'w-' + Date.now() + '-' + Math.random().toString(36).slice(2, 10);
    fetch(base + '/__jobs/submit', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'include',
      body: JSON.stringify({ operation: op, text: mesid, idempotencyKey: key, dry: !!window.__stDryJobs, preset: preset })
    }).then(function (r) {
      if (!r.ok) throw new Error('http ' + r.status);
      return r.json();
    }).then(function (job) {
      toast('已交给电脑 ' + (op === 'swipe_right' ? '下一条 swipe' : '上一条 swipe') + '（#' + job.id + '）');
      watch(job.id);
    }).catch(function () {
      toast('swipe 提交失败，请重试');
    });
  }

  function ensureSwipeButtons() {
    if (document.getElementById('st-swipe-buttons')) return;
    var box = document.createElement('div');
    box.id = 'st-swipe-buttons';
    box.style.cssText = 'position:absolute;right:6px;top:calc(100vh - 250px);z-index:2147483646;display:flex;flex-direction:column;gap:8px';
    var prev = document.createElement('button');
    prev.id = 'st-swipe-prev';
    prev.type = 'button';
    prev.textContent = '‹';
    prev.title = '上一条 swipe';
    prev.style.cssText = 'width:36px;height:36px;border-radius:50%;border:1px solid rgba(255,255,255,.25);background:rgba(22,27,38,.78);color:#e6e9ef;font:700 20px/1 sans-serif;display:flex;align-items:center;justify-content:center';
    prev.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); submitSwipe('swipe_left'); });
    var next = document.createElement('button');
    next.id = 'st-swipe-next';
    next.type = 'button';
    next.textContent = '›';
    next.title = '下一条 swipe';
    next.style.cssText = prev.style.cssText;
    next.addEventListener('click', function (e) { e.preventDefault(); e.stopPropagation(); submitSwipe('swipe_right'); });
    box.appendChild(prev);
    box.appendChild(next);
    (document.body || document.documentElement).appendChild(box);
  }

  function fixMobileUi() {
    if (!document.getElementById('st-mobile-fit')) {
      var fit = document.createElement('style');
      fit.id = 'st-mobile-fit';
      fit.textContent = 'html{-webkit-text-size-adjust:100%;text-size-adjust:100%;}'
        + 'body{max-width:100vw;overflow-x:hidden;}'
        + '#top-settings-holder{max-width:100vw;overflow-x:auto;scrollbar-width:none;}'
        + '#top-settings-holder::-webkit-scrollbar{display:none;}'
        + '@media (max-width:390px){'
        + '#top-settings-holder .drawer-icon{width:32px!important;min-width:32px!important;margin:0!important;padding:0!important;font-size:17px!important;}'
        + '.drawer-content{max-width:calc(100vw - 6px)!important;}'
        + '#chat{max-width:100vw;}'
        + '.mes_text,.mes_block{overflow-wrap:anywhere;}'
        + '#rightSendForm{flex:0 0 68px!important;width:68px!important;min-width:68px!important;justify-content:flex-end!important;}'
        + '#rightSendForm #send_but,#rightSendForm #mes_continue,#rightSendForm #mes_stop{width:32px!important;min-width:32px!important;height:32px!important;flex:0 0 32px!important;margin:0!important;padding:0!important;}'
        + '#send_textarea{min-width:0!important;}'
        + '}';
      (document.head || document.documentElement).appendChild(fit);
    }
    var ta = Array.from(document.querySelectorAll('#send_textarea')).filter(function (el) {
      var r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    })[0] || document.querySelector('#send_textarea');
    if (ta && /未连接/.test(String(ta.placeholder || ''))) {
      ta.placeholder = '输入想发送的消息，或输入 /? 获取帮助';
    }
    var send = document.getElementById('send_but');
    if (send && send.disabled) { send.disabled = false; }
    ['send_but', 'mes_continue'].forEach(function (id) {
      var el = document.getElementById(id);
      if (!el) return;
      el.classList.remove('displayNone');
      if (!el.style.display || el.style.display === 'none') el.style.display = 'flex';
    });
    var zoom = document.querySelector('.zoomed_avatar_img');
    if (zoom && !zoom.getAttribute('src')) {
      try {
        var c = SillyTavern.getContext();
        var ch = c && c.characters && c.characters[c.characterId];
        if (ch && ch.avatar) {
          zoom.src = '/characters/' + encodeURIComponent(ch.avatar);
        }
      } catch (e) { }
    }
    try {
      var layer = document.querySelector('catgod-oracle-layer');
      var sr = layer && layer.shadowRoot;
      if (sr) {
        var cc = SillyTavern.getContext();
        var chr = cc && cc.characters && cc.characters[cc.characterId];
        var fallback = chr && chr.avatar ? ('/characters/' + encodeURIComponent(chr.avatar)) : '';
        if (fallback) {
          sr.querySelectorAll('img').forEach(function (img) {
            if (img.naturalWidth === 0 && !img.dataset.stFallback) {
              img.dataset.stFallback = '1';
              img.removeAttribute('data-failed');
              img.src = fallback;
            }
          });
        }
      }
    } catch (e) { }
  }
  document.addEventListener('DOMContentLoaded', fixMobileUi);
  setInterval(fixMobileUi, 2000);

  document.addEventListener('click', async function (e) {
    if (window.__stPhoneBypass) return;
    var target = e.target;
    var btn = target && target.closest ? target.closest('#send_but') : null;
    if (!btn) return;

    var ta = Array.from(document.querySelectorAll('#send_textarea')).filter(function (el) {
      var r = el.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    })[0] || document.querySelector('#send_textarea');
    var text = ta ? String(ta.value || '').trim() : '';
    if (!text) return;

    e.preventDefault();
    e.stopImmediatePropagation();
    if (busy) {
      if (busySince && Date.now() - busySince > 180000) { busy = false; window.__stJobDebug = { id: 0, status: 'watchdog-reset' }; }
      else { return; }
    }
    busy = true;
    busySince = Date.now();

    var key = 'p-' + Date.now() + '-' + Math.random().toString(36).slice(2, 10);
    var jobPresetEl = document.querySelector('#settings_preset_openai');
    var jobPreset = jobPresetEl ? String(jobPresetEl.value || '') : '';
    var jobChatId = await ensureChatId();
    if (!jobChatId || /^\s/.test(jobChatId) || jobChatId.indexOf(' - ') < 0) {
      busy = false;
      toast('请先选择一个角色，再开始新聊天');
      return;
    }
    fetch(base + '/__jobs/submit', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'include',
      body: JSON.stringify({ text: text, idempotencyKey: key, dry: !!window.__stDryJobs, preset: jobPreset, chatId: jobChatId })
    }).then(function (r) {
      if (!r.ok) throw new Error('http ' + r.status);
      return r.json();
    }).then(function (job) {
      if (ta) { ta.value = ''; ta.dispatchEvent(new Event('input', { bubbles: true })); }
      toast('已交给电脑排队（#' + job.id + '），完成会自动同步');
      watch(job.id);
    }).catch(function () {
      toast('转发失败：请在电脑端检查后重试，输入已保留');
    }).finally(function () {
      setTimeout(function () { busy = false; }, 1500);
    });
  }, true);

  document.addEventListener('click', async function (e) {
    if (window.__stPhoneBypass) return;
    var actionMap = { option_regenerate: 'regenerate', option_impersonate: 'impersonate', option_continue: 'continue', mes_continue: 'continue' };
    var actionEl = null;
    var actionName = '';
    if (e.target && e.target.closest) {
      for (var actionId in actionMap) {
        var found = e.target.closest('#' + actionId);
        if (found) { actionEl = found; actionName = actionMap[actionId]; break; }
      }
    }
    if (!actionEl) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    if (busy) {
      if (busySince && Date.now() - busySince > 180000) { busy = false; window.__stJobDebug = { id: 0, status: 'watchdog-reset' }; }
      else { return; }
    }
    busy = true;
    busySince = Date.now();
    var key = 'r-' + Date.now() + '-' + Math.random().toString(36).slice(2, 10);
    var regenPresetEl = document.querySelector('#settings_preset_openai');
    var regenPreset = regenPresetEl ? String(regenPresetEl.value || '') : '';
    var actionChatId = await ensureChatId();
    fetch(base + '/__jobs/submit', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'include',
      body: JSON.stringify({ operation: actionName, idempotencyKey: key, dry: !!window.__stDryJobs, preset: regenPreset, chatId: actionChatId })
    }).then(function (r) {
      if (!r.ok) throw new Error('http ' + r.status);
      return r.json();
    }).then(function (job) {
      toast('已交给电脑执行 ' + actionName + '（#' + job.id + '）');
      watch(job.id);
    }).catch(function () {
      toast('提交失败，请重试');
    }).finally(function () {
      setTimeout(function () { busy = false; }, 1500);
    });
  }, true);
  document.addEventListener('click', function (e) {
    if (window.__stPhoneBypass) return;
    var sw = e.target && e.target.closest ? e.target.closest('.swipe_right,.swipe_left') : null;
    if (!sw) return;
    var mes = sw.closest('.mes');
    if (!mes) return;
    e.preventDefault();
    e.stopImmediatePropagation();
    if (busy) {
      if (busySince && Date.now() - busySince > 180000) { busy = false; window.__stJobDebug = { id: 0, status: 'watchdog-reset' }; }
      else { return; }
    }
    busy = true;
    busySince = Date.now();
    var op = sw.classList.contains('swipe_right') ? 'swipe_right' : 'swipe_left';
    var mesid = String(mes.getAttribute('mesid') || '');
    var key = 's-' + Date.now() + '-' + Math.random().toString(36).slice(2, 10);
    var presetEl = document.querySelector('#settings_preset_openai');
    var preset = presetEl ? String(presetEl.value || '') : '';
    fetch(base + '/__jobs/submit', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      credentials: 'include',
      body: JSON.stringify({ operation: op, text: mesid, idempotencyKey: key, dry: !!window.__stDryJobs, preset: preset })
    }).then(function (r) {
      if (!r.ok) throw new Error('http ' + r.status);
      return r.json();
    }).then(function (job) {
      toast('已交给电脑切换 swipe（#' + job.id + '）');
      watch(job.id);
    }).catch(function () {
      toast('swipe 提交失败，请重试');
    }).finally(function () {
      setTimeout(function () { busy = false; }, 1500);
    });
  }, true);
})();
""";

    public static string Pc(int port) => $$"""
(function () {
  if (window.__stPcRelay) return;
  window.__stPcRelay = true;
  var base = 'http://127.0.0.1:{{port}}';
  var busy = false;
  var busySince = 0;

  function settle(id, ok, detail) {
    var url = base + '/__jobs/' + encodeURIComponent(id) + '/' + (ok ? 'complete' : 'fail');
    var body = ok ? { result: String(detail || '') } : { error: String(detail || '') };
    return fetch(url, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(body)
    }).catch(function () {});
  }

  async function poll() {
    if (busy) {
      if (busySince && Date.now() - busySince > 600000) {
        var staleId = window.__stCurrentJobId;
        if (staleId) { await settle(staleId, false, 'watchdog-timeout'); }
        try { SillyTavern.getContext().stopGeneration(); } catch (e) { }
        window.__stCurrentJobId = 0;
        busy = false;
        window.__stJobDebug = { id: 0, status: 'watchdog-timeout' };
      } else { return; }
    }
    busy = true;
    busySince = Date.now();
    try {
      var res = await fetch(base + '/__jobs/next', { cache: 'no-store' });
      if (!res.ok || res.status === 204) { busy = false; return; }
      var job = await res.json();
      var actionOps = { regenerate: 1, impersonate: 1, continue: 1 };
      if (!job || (!job.text && !actionOps[job.operation])) { busy = false; return; }
      window.__stCurrentJobId = job.id;
      window.__cbLastJob = job;
      window.__stJobDebug = { id: job.id, status: 'claimed' };

      var baseAt = Date.now();
      var heartbeat = setInterval(function () {
        fetch(base + '/__jobs/' + job.id + '/heartbeat', { method: 'POST' }).catch(function () {});
      }, 30000);

      var done = false;
      function finish(ok, detail) {
        if (done) return;
        done = true;
        clearInterval(heartbeat);
        window.__stJobDebug = { id: job.id, status: ok ? 'completed' : 'failed', detail: String(detail || '') };
        settle(job.id, ok, detail).finally(function () { busy = false; });
      }

      try {
        var hctx = SillyTavern.getContext();
        if (hctx && typeof hctx.getRequestHeaders === 'function') {
          var ctrl = (typeof AbortController !== 'undefined') ? new AbortController() : null;
          var timer = ctrl ? setTimeout(function () { ctrl.abort(); }, 3000) : 0;
          var pre = await fetch('/api/ping', { method: 'POST', headers: hctx.getRequestHeaders({ omitContentType: true }), signal: ctrl ? ctrl.signal : undefined }).catch(function () { return null; });
          if (timer) clearTimeout(timer);
          if (pre && pre.status === 403) {
            await settle(job.id, false, 'csrf-stale');
            location.reload();
            busy = false;
            return;
          }
        }
      } catch (e) { }

      if (job.chatId) {
        var wantChat = String(job.chatId).replace(/\.jsonl$/i, '');
        var chatCtx = SillyTavern.getContext();
        if (chatCtx && String(chatCtx.chatId || '').replace(/\.jsonl$/i, '') !== wantChat) {
          try {
            var charName = wantChat.split(' - ')[0];
            var charList = chatCtx.characters || [];
            var charIndex = -1;
            for (var ci = 0; ci < charList.length; ci++) {
              if (charList[ci] && charList[ci].name === charName) { charIndex = ci; break; }
            }
            if (charIndex >= 0 && typeof chatCtx.selectCharacterById === 'function') {
              chatCtx.selectCharacterById(charIndex);
              await new Promise(function (resolve) { setTimeout(resolve, 700); });
            }
            await SillyTavern.getContext().openCharacterChat(wantChat);
            await new Promise(function (resolve) { setTimeout(resolve, 1200); });
            if (String(SillyTavern.getContext().chatId || '').replace(/\.jsonl$/i, '') !== wantChat) {
              await SillyTavern.getContext().openCharacterChat(wantChat);
              await new Promise(function (resolve) { setTimeout(resolve, 1500); });
            }
          } catch (e) { }
          var finalChat = String(SillyTavern.getContext().chatId || '').replace(/\.jsonl$/i, '');
          if (finalChat !== wantChat) {
            await settle(job.id, false, 'chat-switch-failed');
            busy = false;
            return;
          }
        }
      }

      if (job.preset) {
        var presetEl = document.querySelector('#settings_preset_openai');
        if (presetEl && presetEl.value !== job.preset) {
          presetEl.value = job.preset;
          presetEl.dispatchEvent(new Event('change', { bubbles: true }));
          await new Promise(function (resolve) { setTimeout(resolve, 1200); });
        }
      }

      if (job.dry) {
        await settle(job.id, true, 'dry');
        clearInterval(heartbeat);
        window.__stJobDebug = { id: job.id, status: 'completed-dry' };
        busy = false;
        return;
      }

      var ta = document.querySelector('#send_textarea');
      var btn = document.querySelector('#send_but');
      var actionSelectors = {
        regenerate: '#option_regenerate',
        impersonate: '#option_impersonate',
        continue: '#option_continue'
      };
      var actionSelector = actionSelectors[job.operation] || '';
      var swipeOp = job.operation === 'swipe_right' || job.operation === 'swipe_left';
      var swipeTarget = null;
      if (swipeOp) {
        var mesId = String(job.text || '').replace(/"/g, '');
        var mesEl = mesId ? document.querySelector('.mes[mesid="' + mesId + '"]') : null;
        if (mesEl) { swipeTarget = mesEl.querySelector('.' + job.operation); }
      }

      if (!actionSelector && !swipeOp) {
        if (!ta || !btn) {
          await settle(job.id, false, 'no composer');
          busy = false;
          return;
        }
        ta.value = job.text;
        ta.dispatchEvent(new Event('input', { bubbles: true }));
      }

      async function waitCommit() {
        try { await fetch(base + '/__jobs/' + job.id + '/committing', { method: 'POST' }); } catch (e) {}
        var started = Date.now();
        var quiet = null;
        var finalRev = 0;
        var timer = setInterval(function () {
          var c = window.__stLastChatCommit;
          window.__stCommitDebug = { baseAt: baseAt, at: c && c.at, cond: !!(c && c.at && c.at > baseAt), rev: c && c.revision };
          if (c && c.revision && c.at && c.at > baseAt) {
            var wantUser = job.operation === 'impersonate';
            var roleOk = (c.lastIsUser === null || c.lastIsUser === undefined) ? true : (!!c.lastIsUser === wantUser);
            if (!roleOk) return;
            if (c.revision !== finalRev) {
              finalRev = c.revision;
              if (quiet) clearTimeout(quiet);
              quiet = setTimeout(function () {
                clearInterval(timer);
                finish(true, 'chat-rev-' + finalRev);
              }, 1500);
            }
          }
          if (Date.now() - started > 20000) {
            clearInterval(timer);
            if (quiet) clearTimeout(quiet);
            finish(finalRev > 0, finalRev > 0 ? 'chat-rev-' + finalRev : 'commit-timeout');
          }
        }, 500);
      }

      try {
        var ctx = SillyTavern.getContext();
        var et = ctx.eventTypes || ctx.event_types;
        if (ctx.eventSource && et && et.GENERATION_ENDED) {
          ctx.eventSource.once(et.GENERATION_ENDED, function () { waitCommit(); });
        } else {
          finish(false, 'no event source');
          return;
        }
      } catch (e) {
        finish(false, 'exception: ' + e);
        return;
      }

      if (!window.__stJobNoSend) {
        if (actionSelector) {
          var stopNow = document.querySelector('#mes_stop');
          if (stopNow && stopNow.offsetParent !== null) {
            try { SillyTavern.getContext().stopGeneration(); } catch (e) { }
            await new Promise(function (resolve) { setTimeout(resolve, 1500); });
            if (stopNow.offsetParent !== null) {
              await new Promise(function (resolve) { setTimeout(resolve, 2500); });
            }
            if (stopNow.offsetParent !== null) {
              await settle(job.id, false, 'stuck-generating');
              window.__stCurrentJobId = 0;
              busy = false;
              return;
            }
          }
        }
        if (swipeOp) {
          if (!swipeTarget) { finish(false, 'no swipe target'); return; }
          swipeTarget.click();
        } else if (actionSelector) {
          var actionButton = document.querySelector(actionSelector);
          if (!actionButton) { finish(false, 'no button ' + actionSelector); return; }
          actionButton.click();
        } else {
          btn.click();
        }
      }

      setTimeout(function () {
        try { SillyTavern.getContext().stopGeneration(); } catch (e) { }
        finish(false, 'timeout');
      }, 600000);
    } catch (e) {
      busy = false;
    }
  }

  setInterval(poll, 1500);
})();
""";
}
