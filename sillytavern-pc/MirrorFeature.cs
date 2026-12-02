using System.Text;

namespace SillyTavernPC;

/// <summary>保存 WebView2 CDP screencast 的最新一帧，供手机镜像页拉取。</summary>
internal static class ScreenRelay
{
    private static readonly object Lock = new();
    private static byte[]? _frame;
    private static int _width;
    private static int _height;
    private static long _version;

    public static void Set(byte[] frame, int width, int height)
    {
        lock (Lock)
        {
            _frame = frame;
            _width = width > 0 ? width : _width;
            _height = height > 0 ? height : _height;
            _version++;
        }
    }

    public static (byte[]? Frame, int Width, int Height, long Version) Get()
    {
        lock (Lock)
        {
            return (_frame, _width, _height, _version);
        }
    }
}

internal static class MirrorPage
{
    public const string Html = """
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, user-scalable=no">
<title>SillyTavern 镜像</title>
<style>
  html,body{margin:0;height:100%;background:#000;overflow:hidden}
  #wrap{position:fixed;inset:0;bottom:52px}
  #v{width:100%;height:100%;object-fit:contain;display:block;touch-action:none;background:#000}
  #bar{position:fixed;left:0;right:0;bottom:0;height:52px;display:flex;gap:6px;padding:6px 8px;
    background:#0d1017;border-top:1px solid #1b2130;box-sizing:border-box}
  #t{flex:1;min-width:0;height:40px;border-radius:10px;border:1px solid #262d3d;background:#0b0f16;
    color:#e6e9ef;padding:0 10px;font:15px/1 sans-serif;outline:none}
  #s{width:64px;height:40px;border:0;border-radius:10px;background:#1f6feb;color:#fff;font-weight:600}
  #back{position:fixed;top:8px;left:8px;z-index:5;padding:6px 10px;border-radius:9px;background:rgba(13,16,23,.75);
    color:#c9d1de;font:13px/1 sans-serif;text-decoration:none;border:1px solid #262d3d}
  #hint{position:fixed;top:8px;right:8px;z-index:5;color:#8b96a8;font:12px/1.4 sans-serif;
    background:rgba(13,16,23,.75);padding:5px 8px;border-radius:8px}
</style>
</head>
<body>
<img id="v" src="/__mirror/stream" alt="">
<a id="back" href="/">返回聊天</a>
<div id="hint">点按=点击，拖动=滚动</div>
<div id="bar"><input id="t" placeholder="输入文字到电脑焦点，回车发送"><button id="s">发送</button></div>
<script>
(function(){
  var img=document.getElementById('v');

  function contentRect(){
    var r=img.getBoundingClientRect();
    var iw=img.naturalWidth||1, ih=img.naturalHeight||1;
    if(!iw||!ih) return null;
    var scale=Math.min(r.width/iw,r.height/ih);
    var dw=iw*scale, dh=ih*scale;
    return {left:r.left+(r.width-dw)/2, top:r.top+(r.height-dh)/2, width:dw, height:dh};
  }

  function send(payload){
    return fetch('/__mirror/input',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(payload)});
  }

  function pos(e){
    var c=contentRect();
    if(!c) return null;
    var x=(e.clientX-c.left)/c.width;
    var y=(e.clientY-c.top)/c.height;
    if(x<0||x>1||y<0||y>1) return null;
    return {x:x,y:y};
  }

  var down=null, moved=false, lastY=0;

  img.addEventListener('pointerdown',function(e){
    down=pos(e); moved=false; lastY=e.clientY;
    if(down){ send({kind:'mouse',type:'mousePressed',x:down.x,y:down.y}); }
  });

  img.addEventListener('pointermove',function(e){
    if(!down) return;
    var dy=e.clientY-lastY;
    if(Math.abs(e.clientY-lastY)>4) moved=true;
    lastY=e.clientY;
    if(moved && Math.abs(dy)>2){
      send({kind:'wheel',x:down.x,y:down.y,deltaY:dy*6});
    }
  });

  img.addEventListener('pointerup',function(e){
    var p=pos(e);
    if(down && p && !moved){
      send({kind:'mouse',type:'mouseReleased',x:p.x,y:p.y});
    } else if(down){
      send({kind:'mouse',type:'mouseReleased',x:down.x,y:down.y});
    }
    down=null;
  });

  img.addEventListener('pointercancel',function(){ down=null; });

  document.getElementById('s').addEventListener('click',function(){
    var t=document.getElementById('t');
    var text=t.value;
    if(!text) return;
    send({kind:'text',text:text}).then(function(){
      return send({kind:'key',key:'Enter'});
    });
    t.value='';
  });
})();
</script>
</body>
</html>
""";
}
