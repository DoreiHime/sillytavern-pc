# 维护者流程

本文件是内部发布流程，不是面向用户的说明文档。

## 1. 身份自检

每次推送或发布前运行：

```powershell
.\scripts\verify_release.ps1
```

脚本必须确认：

- `gh` 的活动账户为 `DoreiHime`；
- 仓库所有者为 `DoreiHime`；
- 仓库协作者只有 `DoreiHime`；
- 暂存内容不包含密钥、个人路径、用户数据、二进制包。

任一项不通过时停止上传。

## 2. 文档与更新日志

- 面向 GitHub、发布页和用户的说明文字，先交给 ChatGPT 生成或润色。
- 使用桌面版 ChatGPT，或 Chrome 中的 ChatGPT 网页端；不要使用 DSH 侧边栏。
- ChatGPT 项目：`大肥鱼工作室`。
- 技术故障、重复性问题：提供前因后果与已排除项，请 ChatGPT 会诊。
- 分发说明、README、CHANGELOG：请 ChatGPT 按事实生成。
- 不向 ChatGPT 发送 NSFW 内容、用户聊天记录、API Key、个人路径或其他敏感数据。

## 3. 许可证

- 上游 SillyTavern 为 AGPL-3.0。
- 封装代码和修改同样使用 AGPL-3.0。
- 仓库必须包含 `LICENSE`、`NOTICE` 和完整对应源码。
- 发布二进制时，Release 说明中必须给出源码仓库地址。

## 4. 发布

1. 更新 `CHANGELOG.md` 与版本号。
2. 运行 `scripts/verify_release.ps1`。
3. 提交并推送。
4. 创建 GitHub Release，附加构建产物与校验值。
5. 推送后再次核对账户、仓库所有者与协作者列表。
