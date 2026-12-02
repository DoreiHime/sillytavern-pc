namespace SillyTavernPC;

/// <summary>
/// 注入到 SillyTavern 页面的跨客户端同步脚本：
/// 轮询 /api/chats/recent 的 mtime，发现别的客户端写了聊天就调用 openCharacterChat 重载。
/// 手机版由代理注入 &lt;script&gt;，PC 版由主进程 ExecuteScriptAsync 注入。
/// </summary>
internal static class SyncScript
{
    public const string Js = """
(function () {
  if (window.__stSyncInstalled) return;
  window.__stSyncInstalled = true;

  var lanPort = window.__stLanPort || 0;
  var lanBase = lanPort ? (location.protocol + '//' + location.hostname + ':' + lanPort) : '';
  var token = null;
  var last = null;
  var pending = false;
  var lastBusy = 0;
  var lastReload = 0;

  async function csrf() {
    if (token) return token;
    try {
      var res = await fetch('/csrf-token', { cache: 'no-store' });
      var data = await res.json();
      token = data.token;
    } catch (e) { }
    return token;
  }

  async function post(path, body) {
    var t = await csrf();
    return fetch(path, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': t || '' },
      body: JSON.stringify(body || {})
    });
  }

  function ctx() {
    try { return SillyTavern.getContext(); } catch (e) { return null; }
  }

  function busy() {
    var stop = document.querySelector('#mes_stop');
    return !!(stop && stop.offsetParent !== null);
  }

  async function poll() {
    if (window.__stLiveSync) return;
    var c = ctx();
    if (!c) return;
    var chatId = c.chatId;
    if (!chatId) return;

    var res;
    try { res = await post('/api/chats/recent', {}); } catch (e) { return; }
    if (!res.ok) return;

    var list;
    try { list = await res.json(); } catch (e) { return; }
    if (!Array.isArray(list)) return;

    var entry = null;
    for (var i = 0; i < list.length; i++) {
      var name = list[i].file_name;
      if (name === chatId || name === chatId + '.jsonl') { entry = list[i]; break; }
    }
    if (!entry) return;

    if (last === null) { last = entry.last_mes; return; }
    if (entry.last_mes === last) return;
    last = entry.last_mes;

    if (busy()) { lastBusy = Date.now(); return; }
    if (document.hidden) { pending = true; return; }
    if (Date.now() - lastBusy < 4000) { return; }
    if (Date.now() - lastReload < 3000) { return; }
    lastReload = Date.now();
    location.reload();
  }

  document.addEventListener('visibilitychange', function () {
    if (!document.hidden && pending) { pending = false; poll(); }
  });

  setInterval(poll, 2500);

  // 代理重启/换版本后自动刷新，避免一直用旧页面
  var build = window.__stBuild || '';
  if (build) {
    setInterval(async function () {
      try {
        var res = await fetch(lanBase + '/__version', { cache: 'no-store' });
        if (!res.ok) return;
        var latest = (await res.text()).trim();
        if (latest && latest !== build) { location.reload(); }
      } catch (e) { }
    }, 15000);
  }

  async function pollInstance() {
    try {
      var res = await fetch(lanBase + '/__instance', { cache: 'no-store' });
      if (!res.ok) return;
      var latest = (await res.text()).trim();
      if (!latest) return;
      if (!window.__stInstance) { window.__stInstance = latest; return; }
      if (latest !== window.__stInstance) { location.reload(); }
    } catch (e) { }
  }
  pollInstance();
  setInterval(pollInstance, 7000);
})();
""";
}
