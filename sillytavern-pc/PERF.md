# 客户端性能与资源报告

测试机器：Windows 11 26200 / 16 核 / 32 GB / NVMe；客户端为 `dist-pc\SillyTavern`（.NET 10 自包含 + WebView2 158 + Node 22.11 + SillyTavern 1.19.1 fork）。
测量脚本：`bench.ps1`（启动到 HTTP 200、窗口出现时间、进程树内存/CPU、目录体积）。

> 说明：自动化启动走的是受限令牌，因此基准测试把数据目录指到工作区；真实双击由普通令牌运行，路径权限等价。

## 1. 配置复刻范围

`import-web-data.ps1` 从 `Documents\SillyTavern`（web 版）导入到 `%LOCALAPPDATA%\SillyTavern\st`：

| 内容 | 处理 |
| --- | --- |
| `config.yaml` | 复制，并把 `listen` 改 false、`browserLaunch.enabled` 改 false、`skipContentCheck` 改 true、`extensions.autoUpdate` 改 false、备份上限 200 |
| `data/default-user/*` | 复制（settings、角色卡、聊天、世界书、预设、主题、背景、头像、secrets） |
| `data/default-user/backups`、`*.bak*` | **不复制**（web 版这一项就有 213 MB，且是历史备份） |
| `public/scripts/extensions/third-party/JS-Slash-Runner` | 复制（第三方扩展，9 MB） |

导入结果：43.1 MB，2 张角色卡，13 个聊天文件。

## 2. 启动耗时

| 场景 | 窗口出现 | HTTP 200（界面可交互） |
| --- | --- | --- |
| 空配置 · 首次（要复制代码 + 首次编译） | 0.39 s | 9.7 s |
| 空配置 · 第二次 | 0.40 s | 3.06 s |
| 导入配置 · 首次 | 0.58 s | 25.8 s |
| 导入配置 · 第二次 | 0.40 s | 3.09 s |

首次 25.8 s 的构成：安装代码 1.4 s + 首次数据初始化约 9 s（复制默认内容/生成缩略图）+ 前端库首次编译 7 s + 服务与页面加载约 8 s。第二次起稳定 3 s 左右。

对比改造前的同一套外壳：安装复制 12.2 s、首次就绪 34.6 s。**冷启减少约 8.8 s。**

## 3. 内存（稳定 30 秒后，整棵进程树 Working Set）

| 场景 | 合计 | 外壳 | Node | WebView2 |
| --- | --- | --- | --- | --- |
| 空配置 · 第二次 | 751 MB | 76 MB | 155 MB | 512 MB |
| 导入配置 · 无聊天记录 | 894 MB | 80 MB | 186 MB | ~630 MB |
| 导入配置 · 当前 157 条聊天 | 2.06 GB | 80 MB | 187 MB | 1.79 GB |

定位结论：

- 内存大头是 WebView2 的**页面渲染进程**，随当前聊天长度增长：无聊天 318 MB → 载入 3.2 MB 的聊天后 1.35 GB。这是 SillyTavern 前端渲染消息的行为，浏览器里同样存在，不是外壳引入的。
- 关闭第三方扩展 JS-Slash-Runner 后仍为 1.85 GB，扩展不是主因；`lazyLoadCharacters` 也无效。
- 外壳自身开销约 80 MB，Node 服务约 155–200 MB，WebView2 浏览器/GPU/工具进程约 180–210 MB。

## 4. 磁盘

| 项 | 体积 |
| --- | --- |
| 程序包 `dist-pc\SillyTavern` | 540 MB（.NET 自包含约 100 MB + ST 依赖 280 MB + 源码 59 MB + Node 89 MB） |
| 安装目录 `%LOCALAPPDATA%\SillyTavern\st` | 约 145 MB（代码 56 + 用户数据 43 + 缩略图/缓存） |
| WebView2 缓存 `...\webview` | 37 MB（会随浏览增长） |
| **合计** | **约 722 MB** |

改造前安装目录是 402 MB（339 MB 依赖整份复制），合计约 976 MB。**省下约 254 MB。**

其中 280 MB 的 `node_modules` 不再复制：安装目录里的 `node_modules` 是指向程序包原始目录的 **目录联接（junction）**；创建失败（跨卷/无权限）时自动退回真实复制。

## 5. 空闲 CPU

稳定后 0.1–1.4%（16 核），没有后台空转；最小化时客户端会挂起 WebView2 渲染进程，进一步降低占用。

## 6. 已修复的问题

1. **依赖重复占盘/拖慢首启**：339 MB 的 `node_modules` 每次安装都整份复制。改为目录联接，磁盘 -280 MB，安装从 12.2 s 降到 1.4 s。
2. **备份无限增长**：web 配置 `maxTotalBackups: -1`，备份目录已 213 MB。桌面端导入时封顶 200 份。
3. **WebView2 与服务串行初始化**：改为并行创建环境，界面就绪更早。
4. **最小化后仍占内存/CPU**：窗口最小化时 `TrySuspendAsync()`，恢复时 `Resume()`。
5. **日志目录异常会阻断启动**：日志/目录创建失败不再中断启动（受限令牌、杀软锁目录时更稳）。
6. **配置迁移细节**：`skipContentCheck: true` 避免启动时内容更新检查；`extensions.autoUpdate: false` 避免启动时 git 拉取。

## 7. 仍存在的风险/建议

- **内存随聊天变长**：长聊天（几千条或含大量图片）会显著推高 WebView2 内存。建议长对话拆新聊天，或定期 F5 重载；最小化会自动挂起。
- **WebView2 缓存**长期会涨到数百 MB；可在设置里清缓存，或删除 `%LOCALAPPDATA%\SillyTavern\webview`。
- **首启 25 s**：主要来自 SillyTavern 自己的一次性初始化与前端编译；如需要可做"安装时预热"，代价是安装时间变长。
- **未签名**：首次运行 SmartScreen 需手动放行；对外分发建议签名。
- **无自动更新**：升级 = 替换 `dist-pc` 目录；用户数据在 `%LOCALAPPDATA%`，不会被覆盖。

## 8. 复现

```powershell
# 从 web 版重新导入配置
powershell -ExecutionPolicy Bypass -File import-web-data.ps1

# 启动并测量（冷启先换一个空数据目录）
powershell -ExecutionPolicy Bypass -File bench.ps1 -DataRoot "C:\path\to\data" -Label warm
```
