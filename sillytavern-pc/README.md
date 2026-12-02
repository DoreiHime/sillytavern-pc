# SillyTavern 桌面版（WebView2 外壳）

原生 WinForms 窗口 + Edge WebView2 显示 SillyTavern 页面，后台拉起随包携带的 Node 服务。用户机器不需要装 Node、不需要开浏览器。

> 说明：最初的 Electron 外壳在本机无法启动（空白 Electron 程序都会在 Chromium 初始化阶段被系统 abort），所以改用 WebView2。

## 目录

```
sillytavern-pc/
├─ SillyTavernPC.csproj     # net10.0-windows，WinForms + WebView2
├─ Program.cs               # 入口、单实例、崩溃日志
├─ AppPaths.cs              # 路径解析（数据目录可写探测 + 降级）
├─ ServerManager.cs         # 复制模板、目录联接依赖、选端口、拉起 node、探活、退出清进程树
├─ NetInfo.cs               # 网卡枚举、虚拟网卡过滤、Wi-Fi SSID（WLAN API）
├─ FullUiProxy.cs           # 手机远控：反向代理 + 口令配对
├─ MainForm.cs              # 窗口、菜单、WebView2 策略、手机远控开关
├─ import-web-data.ps1      # 把 web 版配置/数据/扩展导入客户端
├─ bench.ps1                # 启动耗时/内存/CPU/磁盘测量
├─ package.ps1              # 发布 + 组装 dist-pc
├─ usage.txt                # 随包分发的说明
└─ assets/app.ico
```

产物：`dist-pc/SillyTavern/`（`SillyTavern.exe` + `server/st` + `server/node` + `install.cmd`）。

## 手机远控（唯一模式，默认开启）

启动后自动开启，手机打开提示地址即是完整的 SillyTavern 页面（悬浮窗、Markdown、主题、扩展都在）。实现：`FullUiProxy.cs` 在 8766 起一个带口令鉴权的 TCP 反向代理，把请求原样转给 `127.0.0.1:<ST端口>`；SillyTavern 本身仍只监听回环。

- 口令：`服务 → 设置手机配对码`，4–10 位，存 `remote-pin.txt`；留空 = 不鉴权。手机输入一次后写 Cookie（`st_remote`）自动记住；错 5 次锁 60 秒。
- 地址：按真实网卡列出，过滤 Clash/TUN/VMware 等虚拟网卡；带网关的物理网卡优先；Wi-Fi 用 WLAN API 取当前 SSID 标注。所有地址一次复制到剪贴板。
- 代理细节：保留原始 `Host`（SillyTavern 的 CSRF 按 Origin/Host 校验）、转发 `Cookie`（`cookie-session` 需要）、请求头后双向直通（POST 与流式响应都走这里）。
- 开关：`服务 → 开启/关闭手机远控`；`ST_REMOTE=0` 可禁用默认开启。

## 同屏模式（原生 DOM 远程操作，推荐）

`/__cb` 页面用 rrweb 重放 PC 的真实 DOM（不是视频）：PC 端注入 `rrweb.record`，事件经 `/__cb/record` 存入环形缓存，手机通过 `/__cb/events` SSE 拉到 Replayer 里实时重放；快照上限 32 MB，新的 FullSnapshot 会重建缓存。手机点按/拖动/输入按 CSS 选择器回灌 `/__cb/input`，PC 用 CDP 真实鼠标/键盘事件执行，所以悬浮窗、设置面板、滑杆、下拉框都在 PC 上真实生效并即时保存。资源地址（含 CSS 内的 `127.0.0.1:8001`）重写为相对路径，经代理加载。

## 手机发送、电脑生成

手机页面注入的脚本会拦截 `#send_but` 的点击，把输入文本 POST 到代理的 `/__pc/pending`；PC 页面注入的脚本每 1.5 秒轮询这个队列，取到任务后写入 `#send_textarea` 并触发发送，由电脑页面完成生成和保存。手机端只负责显示，所以切后台/锁屏不会中断生成；保存后手机靠 mtime 轮询自动重载，看到同一条回复。代理不可达时手机回退到本机生成。

## 镜像模式（悬浮窗/参数/便签）

手机页右下角的「镜像」按钮进入 `/__mirror`：PC 的 WebView2 通过 CDP `Page.startScreencast` 持续输出 JPEG，`ScreenRelay` 保存最新帧，镜像页每 220 ms 拉一次 `/__mirror/frame`（带 `X-Screen-W/H`）；点按/拖动/文字通过 `/__mirror/input` 转成 `Input.dispatchMouseEvent`、`Input.insertText`、`Input.dispatchKeyEvent`，直接在 PC 页面上执行。因此悬浮窗参数、小纸条、扩展面板这些不经过聊天发送按钮的操作，效果和坐在电脑前一样，生成也永远在 PC。

## 构建与导入

```powershell
powershell -ExecutionPolicy Bypass -File package.ps1
powershell -ExecutionPolicy Bypass -File import-web-data.ps1
```

## 运行时行为

- 数据根目录：`%LOCALAPPDATA%\SillyTavern`（可用 `ST_DESKTOP_USER_DATA` 覆盖；不可写时自动降级到程序目录 `userdata` 或 `%TEMP%`）。
- `st\` 是安装副本：复制约 56 MB 代码，`node_modules`（280 MB）用目录联接指向程序包，不占第二份磁盘。
- 服务只监听 `127.0.0.1`；端口从 `port.json` 记忆，占用则顺延。
- 手机远控开启时，最小化不挂起 WebView2，避免页面被冻结。
- 关闭窗口时 `taskkill /PID … /T /F` 结束 node 进程树。

## 实测

| 指标 | 结果 |
| --- | --- |
| 窗口出现 | 0.4 s |
| 第二次启动到可交互 | 3.1 s |
| 首次启动 | 25.8 s（一次性初始化 + 前端编译） |
| 常驻内存 | 空配置 751 MB；载入聊天约 2.0 GB（主要为 WebView2 页面） |
| 安装后占用 | 约 722 MB |
| 空闲 CPU | 0.1–1.4% |

## 已知限制

- 单文件发布在本机启动即退出，因此保持目录式发布。
- 内存随当前聊天长度增长，属于 SillyTavern 前端行为。
- 未签名；无自动更新（升级即替换目录，用户数据不丢）。
