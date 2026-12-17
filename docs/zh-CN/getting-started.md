# 开始使用 SessionMonitor

[下载 Windows 版](https://github.com/HaoYang-98/session-monitor/releases/latest) · [观看 4 分 46 秒上手教程](https://haoyang-98.github.io/session-monitor/?lang=zh#start) · [English](../en-US/getting-started.md)

准备一台运行 Windows 10（2004 或更高版本）或 Windows 11 的 x64 电脑。运行 Codex 的 Linux 服务器需要支持 SSH，并安装 Python 3.10 或更高版本。

## 连接第一台服务器

1. **启动应用**。运行安装程序，或完整解压免安装 ZIP 后打开 `SessionMonitor.exe`。两种版本共用 `%LOCALAPPDATA%\SessionMonitor` 中的设置。
2. **添加服务器**。展开灵动岛，打开 **管理会话 → 服务器连接 → 添加服务器**。填写 SSH 信息，使用在这台服务器上运行 Codex 的 Linux 账号。
3. **启动采集端**。点击 **安装/启动采集端**，首次连接时核对服务器指纹。在服务器的 Codex 中输入 `/hooks`，查看状态采集钩子并按提示确认。
4. **选择会话**。回到 **会话列表**，点击 **连接并刷新会话**，勾选要关注的会话，再点 **应用选择**。添加其他服务器时重复以上连接步骤即可。

收起灵动岛后，蓝环表示执行中，黄环表示等待回复或审批，绿环表示已完成。展开即可查看会话名称。Windows 能读取键鼠电量时，灵动岛还会显示电量环。

## 接收桌面和 iPhone 提醒

在 **管理会话 → 显示与通知** 中，分别设置桌面通知和 Bark 手机推送。

使用 iPhone 时，从 Bark 复制推送地址或设备 Key，填入 **手机推送（Bark）**，点击 **发送测试通知**。勾选 **启用 Bark 手机推送** 和需要的提醒类型，再点 **应用选择**。保持 Windows 上的 SessionMonitor 运行并连接服务器，选中会话的状态发生变化时才会推送。

## 查看 Codex 额度

在 **显示与通知 → Codex 额度来源** 选择一台服务器。该服务器的 Codex CLI 需要通过 ChatGPT 登录，单独使用 API Key 无法读取额度。采集端从 Linux 访问 `chatgpt.com`，通过 SSH 返回额度和重置时间，登录令牌留在 Linux 上。

- **使用服务器现有网络**。代理端口留空即可。Windows 上的代理或 VPN 不会自动转给服务器。
- **指定 HTTP 代理**。填写 Linux 能访问的 IP 和 HTTP 或混合端口。`127.0.0.1` 指所选的 Linux 服务器。点击 **测试额度读取**，成功后点 **应用选择**。

额度读取失败时，已连接的会话仍会刷新。

## 连接排查

- **找不到 Python**。通常可以留空 Python 路径。使用 Conda 或虚拟环境时，在 Linux 上激活环境，再运行下面的命令。版本合格时，将输出填入 **Python 路径**。

  ```sh
  python3 -c 'import sys; sys.exit("Python 3.10+ required") if sys.version_info < (3, 10) else print(sys.executable)'
  ```

- **连接成功但列表为空**。确认 SSH 账号与运行 Codex 的账号一致。若使用了自定义 `CODEX_HOME`，检查采集端是否指向同一目录。更多步骤见 [Linux 采集器指南](../../tools/remote-codex/README.zh-CN.txt)。

<details>
<summary>从源码构建</summary>

在安装了 .NET 10 SDK 的 Windows 电脑上，从项目根目录运行 PowerShell 命令。

```powershell
dotnet build BrimDeck.sln -c Release
./scripts/Publish-Release.ps1 -Version 0.1.5
```

安装程序、免安装 ZIP 和更新文件会写入 `artifacts/releases`。版本号对应 [发布说明](../../releases/0.1.5.md)。

</details>
