# Get started with SessionMonitor

[Download for Windows](https://github.com/HaoYang-98/session-monitor/releases/latest) · [Watch the 4:46 tutorial](https://haoyang-98.github.io/session-monitor/#start) · [简体中文](../zh-CN/getting-started.md)

Use a Windows 10 (version 2004 or later) or Windows 11 PC with an x64 processor. The Linux server running Codex needs SSH access and Python 3.10 or later.

## Connect your first server

1. **Start the app.** Run the installer or extract the entire portable ZIP and open `SessionMonitor.exe`. Both editions share settings in `%LOCALAPPDATA%\SessionMonitor`.
2. **Add a server.** Expand the desktop island and open **Manage sessions → Server connections → Add server**. Enter your SSH details using the Linux account that runs Codex.
3. **Start the collector.** Select **Install/start collector** and verify the host fingerprint on first connection. In Codex on the server, enter `/hooks` to review and approve the status hooks when prompted.
4. **Choose sessions.** Under **Sessions**, select **Connect and refresh sessions**. Check the sessions you want to follow and click **Apply selection**. Repeat the connection steps for other servers.

Blue rings indicate running sessions, yellow rings mean Codex needs a reply or approval, and green rings mean the turn is complete. Expand the island to see session names. Battery rings appear when Windows reports a mouse or keyboard battery level.

## Get desktop and iPhone alerts

Open **Manage sessions → Display & notifications**. You can enable Windows and iPhone alerts independently.

For iPhone alerts, paste your Bark push URL or device key into **Phone notifications (Bark)**, then select **Send test notification**. Check **Enable Bark phone notifications**, choose the events you want and click **Apply selection**. Keep SessionMonitor running on Windows and connected to receive alerts when a selected session changes state.

## Check your Codex quota

Under **Display & notifications → Codex quota source**, choose one server. Sign in to the Codex CLI with ChatGPT on that server. An API key alone cannot provide quota data. The Linux collector contacts `chatgpt.com` and returns usage and reset times over SSH. The sign-in token stays on Linux.

- **Use the server’s network settings.** Leave the proxy port blank. SessionMonitor does not forward your Windows proxy or VPN to Linux.
- **Use an HTTP proxy.** Enter an IP address and an HTTP or mixed port reachable from Linux. Here, `127.0.0.1` means the selected Linux server. Select **Test quota**, then **Apply selection**.

Connected sessions keep updating even if the quota request fails.

## Troubleshooting

- **Python not found.** Normally, leave the Python path blank. For Conda or a virtual environment, activate it on Linux and run the command below. If the version qualifies, paste the resulting path into **Python path**.

  ```sh
  python3 -c 'import sys; sys.exit("Python 3.10+ required") if sys.version_info < (3, 10) else print(sys.executable)'
  ```

- **Connected but no sessions appear.** Check that SSH and Codex use the same Linux account. If you set a custom `CODEX_HOME`, make sure the collector uses that directory too. See the [Linux collector guide in Chinese](../../tools/remote-codex/README.zh-CN.txt) for more details.

<details>
<summary>Build from source</summary>

On Windows with the .NET 10 SDK installed, run these commands in PowerShell from the repository root.

```powershell
dotnet build BrimDeck.sln -c Release
./scripts/Publish-Release.ps1 -Version 0.1.5
```

The installer, portable ZIP and update files go to `artifacts/releases`. The version must match the [release notes](../../releases/0.1.5.md).

</details>
