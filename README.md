# SillyTavern PC

由大肥鱼工作室维护的 SillyTavern Windows 桌面封装项目。

当前版本：`1.0.1`

- 仓库：https://github.com/DoreiHime/sillytavern-pc
- 上游版本：SillyTavern 1.19.1
- Node.js 版本：22
- 桌面框架：.NET 10 + WebView2
- 开源许可证：AGPL-3.0

## 1. 项目简介

SillyTavern PC 使用 .NET 10 和 WebView2 对 SillyTavern 进行 Windows 桌面封装，内置 SillyTavern 1.19.1 及 Node.js 22 运行环境。

SillyTavern 服务在 PC 本地运行。移动设备可通过局域网浏览器访问服务，并向 PC 端提交操作任务。

生成任务由 PC Worker 统一执行，聊天回复由 PC 端串行写入。移动端不独立执行模型生成。

本项目基于 SillyTavern 进行封装和修改，不属于 SillyTavern 官方桌面客户端。

## 2. 功能

- 基于 WebView2 的 Windows 桌面客户端。
- 内置 SillyTavern 1.19.1 和 Node.js 22。
- 支持通过局域网浏览器进行移动端远程控制。
- 支持移动端提交发送、停止生成及重新生成任务。
- 通过 `chatId` 定位生成任务对应的目标聊天。
- 生成期间暂停 PC 端跟随聊天切换，避免回复写入错误聊天。
- 通过 Worker 看门狗处理卡死的在途任务。
- 适配安卓端发送区域及 360px 宽度的移动端布局。
- 保留 SillyTavern 原生停止生成按钮。

## 3. 系统要求

### PC 运行环境

- Windows 操作系统。
- Microsoft Edge WebView2 Runtime。
- 可用的本地存储空间。
- 使用移动端远控时，PC 需具备可访问的局域网连接。

发布包内置 Node.js 22，无需为运行发布包单独安装 Node.js。

### 移动端运行环境

- 支持访问局域网地址的浏览器。
- 与 PC 处于网络互通的局域网环境。

移动端访问期间，PC 端程序及相关服务需保持运行。

## 4. 安装与升级

### 4.1 安装

1. 如有发布包，可从仓库的 [Releases](https://github.com/DoreiHime/sillytavern-pc/releases) 页面获取；也可自行从源码构建。
2. 将发布包完整解压至本地目录。
3. 确认系统已安装 WebView2 Runtime。
4. 启动 SillyTavern PC 桌面程序。
5. 根据使用需求配置 SillyTavern 的模型连接及相关设置。

发布包不包含维护者的聊天记录、个人设置或 API Key。

### 4.2 移动端访问

1. 启动 PC 端程序。
2. 确保移动设备能够访问 PC 所在的局域网。
3. 在移动端浏览器中打开 PC 服务对应的局域网地址及端口。
4. 通过移动端页面提交操作任务。

若无法访问，请检查局域网连接、服务运行状态及 Windows 防火墙设置。

不建议将本地服务直接暴露至公网。

### 4.3 升级

1. 停止当前运行的桌面程序及相关服务。
2. 备份原有用户数据，包括聊天记录、角色卡、设置及扩展相关数据。
3. 将新版本解压至独立目录。
4. 根据实际数据目录配置迁移用户数据。
5. 启动新版本，检查聊天记录、角色卡及模型连接设置是否正常。

建议在确认新版本正常运行后，再清理旧版本。

不要在未备份用户数据的情况下直接覆盖或删除旧版本目录。

## 5. 仓库结构

```text
.
├── sillytavern-pc/
├── sillytavern-desktop/
│   └── vendor/
│       └── sillytavern/
├── dist-pc/
├── CHANGELOG.md
└── README.md
```

| 路径 | 说明 |
| --- | --- |
| `sillytavern-pc/` | C# 桌面壳、Kestrel/YARP、Worker、LiveSync、RelayScripts、JobStore 及打包脚本。 |
| `sillytavern-desktop/vendor/sillytavern/` | SillyTavern 1.19.1 源码及运行依赖相关文件。 |
| `dist-pc/` | 本地构建和打包产物目录，不提交二进制 ZIP 发布包。 |
| `CHANGELOG.md` | 版本变更记录。 |
| `README.md` | 项目说明及使用文档。 |

`node_modules` 不提交至 Git 仓库，由构建流程安装。

## 6. 从源码构建

### 6.1 构建环境

- Windows
- .NET 10 SDK
- Node.js 22
- Git
- PowerShell

### 6.2 获取源码

```powershell
git clone https://github.com/DoreiHime/sillytavern-pc.git
cd sillytavern-pc
```

### 6.3 执行打包

在仓库根目录执行：

```powershell
.\sillytavern-pc\package.ps1
```

构建流程安装 SillyTavern 所需的 Node.js 依赖，并执行桌面程序打包。

本地打包产物位于：

```text
dist-pc/
```

构建产物及 `node_modules` 不作为源码提交。

## 7. 数据目录

本项目区分程序源码、构建产物和运行时用户数据。

### 7.1 默认数据

公开仓库及发布包中的默认数据仅保留：

- 用于保留必要目录结构的 `.gitkeep` 文件。
- 归一化后的默认 Assistant 角色卡。

默认 Assistant 角色卡已对相关数组字段进行归一化处理，避免字段类型异常导致的生成错误。

### 7.2 用户数据

运行时用户数据包括但不限于：

- 聊天记录。
- 用户角色卡。
- SillyTavern 设置。
- 模型连接配置及 API Key。
- 扩展相关设置及数据。

实际数据目录以当前运行环境及 SillyTavern 配置为准。

用户数据不随公开仓库或发布包分发。升级、重新构建或清理旧版本前，应先确认并备份实际使用的数据目录。

### 7.3 提交与发布要求

提交源码或制作发布包前，应确认不包含以下内容：

- 用户聊天记录及个人设置。
- API Key、访问令牌及其他敏感配置。
- 个人环境的绝对路径。
- `node_modules`。
- 本地构建产物及二进制 ZIP 发布包。

## 8. 任务执行机制

移动端负责提交操作任务，PC 端负责执行生成及回复写入。

基本流程如下：

1. 移动端发送任务前补齐目标聊天的 `chatId`。
2. 服务端接收并记录任务。
3. PC Worker 领取任务，切换至目标聊天。
4. PC 端执行对应的生成操作。
5. 生成期间暂停跟随聊天切换。
6. 服务端根据 `messageCount` 和 `lastIsUser` 判断发送类任务是否完成。
7. 生成结束后，PC 端恢复聊天切换。

发送类任务不以动作触发成功作为完成依据，仅在最后一条消息为助手消息时判定完成。

Worker 看门狗负责将卡死的在途任务标记为失败，避免任务持续占用执行流程。

## 9. 已知限制

- 移动端暂不支持 swipe。
- 移动端依赖 PC 端运行，不能脱离 PC 独立执行生成任务。
- 生成及回复写入采用 PC 单写者串行机制，不支持多个生成任务并行写入。
- PC 端在生成期间不跟随聊天切换，相关切换操作在生成结束后执行。

## 10. 版本记录

当前版本为 `1.0.1`，首次公开发布日期为 `2026-12-02`。

完整变更记录参见 [CHANGELOG.md](CHANGELOG.md)。

## 11. 许可证与上游署名

本项目采用 GNU Affero General Public License v3.0（AGPL-3.0）许可证。

内置的 SillyTavern 源码基于上游 1.19.1 版本，其原始代码采用 AGPL-3.0 许可证。本项目的桌面封装代码及对 SillyTavern 的修改同样采用 AGPL-3.0 许可证。

上游项目：

- 项目名称：SillyTavern
- 项目仓库：https://github.com/SillyTavern/SillyTavern
- 项目文档：https://docs.sillytavern.app/
- 内置版本：1.19.1
- 开源许可证：AGPL-3.0

SillyTavern 原始代码的版权归其原作者及贡献者所有。

本项目保留上游版权声明及许可证要求。修改、再分发或通过网络提供修改后的程序服务时，应遵守 AGPL-3.0 的相关义务。

许可证全文：https://www.gnu.org/licenses/agpl-3.0.html

## 12. 项目维护

维护方：大肥鱼工作室

问题反馈及源码贡献：

https://github.com/DoreiHime/sillytavern-pc/issues

提交问题时，请提供程序版本、操作系统、问题复现步骤及必要的脱敏日志。

请勿在公开 Issue 中提交 API Key、完整私人聊天记录或其他敏感信息。
