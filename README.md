# <img src="scripts/icon/SessionMonitor.png" width="40" height="40" alt=""> SessionMonitor

[简体中文](README.zh-CN.md) · [Project website](https://haoyang-98.github.io/session-monitor/) · [38-second demo](https://haoyang-98.github.io/session-monitor/#film)

SessionMonitor is a Windows desktop island for monitoring Codex sessions on Linux servers over SSH. Expand it to see the sessions you selected, their states, and quota reset times. The compact view shows status rings and battery rings when Windows reports a mouse or keyboard battery.

## Quick start

1. On Windows 10 version 2004 or later or Windows 11 (x64), check [Releases](https://github.com/HaoYang-98/session-monitor/releases) for an installer or portable ZIP. For the portable version, extract the ZIP and open `SessionMonitor.exe`. If no packages are available yet, [build from source](#build).
2. Open the island and select **Manage sessions → Server connections**. Add a Linux host, enter its SSH details, verify the host fingerprint, then select **Install/start collector**. Use the same Linux account that runs Codex. The collector needs Python 3.10 or later.
3. Open **Sessions**, select the sessions to monitor, and apply your changes. Completion and waiting-for-input notices can be enabled on the desktop or through Bark.

Each Windows edition stores its settings in `%LOCALAPPDATA%\SessionMonitor`.

## Codex quota

In **Manage sessions → Display & notifications**, choose a quota source. That Linux collector uses its local Codex CLI ChatGPT sign-in to request quota from `chatgpt.com` over HTTPS. It returns usage windows and reset times through the SSH connection. The sign-in token stays on the server.

The collector can use direct access or an HTTP proxy reachable from Linux. Set its IP and port in the quota section, choose **Test quota**, then apply. The default IP, `127.0.0.1`, means the selected Linux host. Leave the port blank to use the server's existing settings. Configure the Linux route separately from any Windows proxy or VPN. Quota is optional. Session status continues to refresh if the quota endpoint is unreachable.

For Python selection, proxy setup, and connection troubleshooting, see the [collector guide in Chinese](tools/remote-codex/README.zh-CN.txt).

## Build

On Windows with .NET 10 SDK and PowerShell, run:

```powershell
dotnet build BrimDeck.sln -c Release
./scripts/Publish-Release.ps1 -Version 0.1.5
```

The release script writes the installer, portable ZIP, and update files to `artifacts/releases`. See the [0.1.5 release notes](releases/0.1.5.md).

## Credits

SessionMonitor is an Apache-2.0 fork of [BrimDeck](https://github.com/MoFeng2223/BrimDeck) by MoFeng2223 and contributors. See [LICENSE](LICENSE), [NOTICE](NOTICE), and [third-party notices](src/BrimDeck/ThirdPartyNotices.txt).
