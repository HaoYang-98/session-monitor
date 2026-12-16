SessionMonitor Linux 采集器

安装与连接

在 Windows 的「管理会话 → 服务器连接」中添加 Linux 服务器。用启动 Codex 的同一个 Linux 账号，通过 SSH 登录并核对指纹，再点击「安装/启动采集端」。采集器以该用户运行，默认监听 Linux 的 127.0.0.1:8765。Windows 通过 SSH 转发读取；已有手动 SSH 隧道时也可填 Windows 本机转发的 URL。

Python 路径可留空，让安装程序查找 Python 3.10 以上的解释器。若服务器使用 Conda 或虚拟环境，可先在 Linux 激活对应环境，再运行下面的命令。符合版本要求时才输出路径，可将输出填进「Python 路径」。

    python3 -c 'import sys; sys.exit("Python 3.10+ required") if sys.version_info < (3, 10) else print(sys.executable)'

会话

安装后刷新会话列表，勾选要监控的会话并应用。采集器读取当前 Linux 用户的 Codex 会话记录。运行中的 Codex 可使用 /hooks 查看采集器安装的观察钩子，按 Codex 提示确认。

额度与代理

额度来源可以只选一台服务器，其余服务器继续报告会话状态。采集器读取所选 Linux 用户的 Codex CLI ChatGPT 登录，并从该服务器向 chatgpt.com 发起 HTTPS 请求。它通过 SSH 返回用量窗口、重置时间或错误状态，令牌保留在 Linux。只使用 API Key 登录时，采集器没有所需的 ChatGPT 登录。

使用 SessionMonitor 0.1.1 时，先通过「服务器连接 → 安装/启动采集端」更新选中的 Linux 采集器。到「显示与通知 → 灵动岛显示」选择额度来源，再填 Linux 能访问的 HTTP 代理 IP 和端口。默认 IP 127.0.0.1 指这台 Linux。可填代理的 HTTP 或混合端口，测试成功后点击「应用选择」。留空端口时使用服务器原有网络配置。代理测试只读额度，应用之后才修改 Linux 上的额度代理。

也可以在 Linux 上使用相同账号，进入仓库中的 tools/remote-codex 目录运行安装脚本。下面的端口是示例，换成 Linux 能访问的代理地址：

    export HTTPS_PROXY=http://127.0.0.1:7890
    bash install.sh

安装脚本把代理环境写入用户目录中权限为 0600 的 network.env，重启采集器后生效。默认文件位于 ~/.local/share/brimdeck-codex/network.env。不带代理变量的后续 SSH 更新会保留这个文件。恢复直连时清除文件中的代理配置并重启采集器。如果使用自定义 CODEX_HOME 或采集端端口，请在安装终端中保留对应环境配置，端口变量是 BRIMDECK_COLLECTOR_PORT。

Windows 上的 VPN 或代理不会由 SessionMonitor 自动传给服务器。采集端使用 Python urllib 的 HTTP(S) 代理能力。如果只提供 SOCKS 出口，可在 Linux 网络环境中使用兼容的 HTTP 代理入口。

排查

1. 服务器在线但额度灰色时，先核对「额度来源」和 Linux 上的 Codex CLI ChatGPT 登录，再检查该用户和采集器能否访问 chatgpt.com。Linux 可用 curl -I --connect-timeout 5 https://chatgpt.com 检查 HTTPS 连通性，额度还需要有效登录。
2. Linux 用户服务状态可用 systemctl --user status brimdeck-codex.service 查看。SessionMonitor 保留此服务名以便原有采集器就地更新。
3. 若 SSH 连接可用而会话列表为空，核对 SSH 用户、Codex 用户和 CODEX_HOME。完成代理配置或更新采集器后，回到 Windows 刷新。
4. 手机提醒可在「显示与通知」填写 Bark App 复制的推送地址，再发送测试通知。可填写形如 https://api.day.app/YOUR_KEY/ 的地址，其中 YOUR_KEY 需替换为你的设备 Key。
