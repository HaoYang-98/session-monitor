# <img src="scripts/icon/SessionMonitor.png" width="40" height="40" alt=""> SessionMonitor

[English](README.md) · [项目官网](https://haoyang-98.github.io/session-monitor/) · [38 秒产品演示](https://haoyang-98.github.io/session-monitor/#film)

SessionMonitor 是一个 Windows 桌面灵动岛，通过 SSH 查看多台 Linux 服务器上的 Codex 会话。收起时用圆环看状态，展开后可以查看选中的会话、等待回复提醒和额度重置时间。Windows 能识别的鼠标和键盘电量也可用圆环显示。

## 开始使用

1. 使用 Windows 10 2004 或更新版本、Windows 11（x64）。从 [Releases](https://github.com/HaoYang-98/session-monitor/releases) 下载安装版，或解压免安装 ZIP 后打开 `SessionMonitor.exe`。如果还没有发布安装包，可以[从源码构建](#构建)。
2. 展开灵动岛，打开 **管理会话 → 服务器连接**，添加 Linux 主机，填写 SSH 信息并核对服务器指纹。用实际运行 Codex 的 Linux 账号连接，点击 **安装/启动采集端**。服务器需要 Python 3.10 或更高版本。
3. 打开 **会话列表**，勾选要监控的会话，点击 **应用选择**。可在 **显示与通知** 中开启桌面提醒或 Bark 推送。

安装版和免安装版都把设置保存到 `%LOCALAPPDATA%\SessionMonitor`。首次使用从空的服务器列表开始。

## Codex 额度从哪里来

在 **管理会话 → 显示与通知 → Codex 额度来源** 选择一台服务器。那台 Linux 上的采集器使用本机 Codex CLI 的 ChatGPT 登录，通过 HTTPS 请求 `chatgpt.com` 的额度，再通过 SSH 把用量窗口和重置时间发回 Windows。登录令牌保存在 Linux 上。

Linux 能直接访问 `chatgpt.com` 时即可读取。Linux 需要代理时，可在同一页填写额度代理 IP 和 HTTP 端口，点击「测试额度读取」，成功后点击「应用选择」。默认 IP 127.0.0.1 指所选 Linux，端口留空沿用服务器配置。SessionMonitor 依赖 Linux 已有的网络出口，Windows 的代理或 VPN 需要单独配置给 Linux 才能使用。额度不可用时，已连接服务器的会话继续刷新。

[Linux 采集器指南](tools/remote-codex/README.zh-CN.txt)包含 Python 路径、代理配置、更新和故障排查。

## 构建

在装有 .NET 10 SDK 的 Windows 上，用 PowerShell 运行：

```powershell
dotnet build BrimDeck.sln -c Release
./scripts/Publish-Release.ps1 -Version 0.1.5
```

安装版、免安装 ZIP 和更新文件在 `artifacts/releases`。参见 [0.1.5 发布说明](releases/0.1.5.md)。

## 开源与署名

SessionMonitor 基于 MoFeng2223 和贡献者开发的 [BrimDeck](https://github.com/MoFeng2223/BrimDeck)，沿用 Apache-2.0 许可证，保留上游提交历史和署名。参见 [LICENSE](LICENSE)、[NOTICE](NOTICE) 和[第三方声明](src/BrimDeck/ThirdPartyNotices.txt)。
