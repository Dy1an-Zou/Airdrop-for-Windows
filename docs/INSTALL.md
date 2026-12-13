# 安装与卸载 · Installation and removal

**Airdrop for Windows 0.2.10 · MT7925 x64 · 实验预览版 / Experimental preview**

[中文介绍](../README.md) · [English overview](../README.en.md) · [English instructions](#english)

## 安装前

0.2.10 只提供 MT7925 ZIP 安装包。RTL8852CE 用户请查看 [0.2.5 社区预览](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)和[对应安装说明](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md)。

- Windows 11 x64，系统构建 26100 及以上，已安装 .NET Desktop Runtime 10 x64 和 PowerShell 7。
- 仅一块匹配的专用 MediaTek MT7925 PCIe 网卡，硬件 ID 为 `PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00`。
- 已配置并正常运行的 `mt7925_bringup` 实验驱动。原厂 Wi-Fi 驱动不满足要求。专用网卡运行实验驱动时无法同时用于普通 Wi-Fi 联网。
- 使用同一个属于管理员组的 Windows 账户安装和卸载。仅运行脚本时提升权限。

安装脚本不会安装或替换网卡驱动，也不会更改测试签名设置。详见[硬件要求](HARDWARE.md)。

## 安装或从旧版迁移

1. 从 [0.2.10 发布页](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10)下载 [Airdrop-for-Windows-0.2.10-MT7925-x64.zip](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip)、[SHA256SUMS.txt](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/SHA256SUMS.txt) 和 [START-HERE.md](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/START-HERE.md)。ZIP 内含程序、原生组件对应源码及安装和卸载脚本。GitHub 自动生成的源码压缩包无法直接安装。
2. 在下载目录打开 PowerShell 7，运行以下命令。将输出的哈希值与 `SHA256SUMS.txt` 中该 ZIP 的值逐位核对。若不一致，请停止安装。

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath .\Airdrop-for-Windows-0.2.10-MT7925-x64.zip
   ```

3. **已有旧版时，先关闭 AirDrop，再从托盘选择「退出」并等待无线助手停止，再使用原版本的卸载方式。** 使用 0.2.5 EXE 安装的用户可在 Windows「设置 → 应用 → 已安装的应用」中卸载 **Airdrop for Windows**。详见[旧版说明](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md)。0.2.10 不支持覆盖安装。
4. 将 ZIP 完整解压到新的空文件夹。把 `SHA256SUMS.txt` 和 `START-HERE.md` 留在外面，脚本会拒绝清单以外的文件。
5. 以管理员身份打开 **PowerShell 7**，进入包含 `runtime-manifest.json` 的解压根目录，运行安装脚本。

   ```powershell
   .\scripts\install-xiatiao.ps1
   ```

6. 看到 `installed` 后，从开始菜单以**普通权限**打开 **Airdrop for Windows**。安装脚本会注册无线助手、开始菜单快捷方式和登录时隐藏启动项。请保留 ZIP 供日后卸载使用。

> [!IMPORTANT]
> 首次使用时 AirDrop 默认开启，已有配置会沿用上次的开关状态。开启后，附近设备发来的文件和网页链接会自动保存，无需逐次确认。关闭窗口后程序仍在托盘接收。用完请在托盘菜单中关闭 AirDrop。

默认使用信道 6。仅在本机已配置中国大陆室内模式和指定 Mac 时，程序才会在启动时根据该 Mac 的可用时隙尝试信道 149。传输过程中不会切换信道。

## 卸载 0.2.10

从托盘选择「退出」，等待应用与无线助手正常停止。使用当初安装的 Windows 账户，以管理员身份打开 PowerShell 7，进入 0.2.10 ZIP 的解压根目录并运行以下脚本。

```powershell
.\scripts\uninstall-xiatiao.ps1
```

卸载会移除 `%ProgramFiles%\XiatiaoAirDrop` 内的程序、快捷方式、启动项和无线助手任务。已收到的文件留在原保存位置，设置、接收记录和运行时身份保留在 `%LOCALAPPDATA%\XiatiaoAirDrop`。诊断数据和网卡驱动也会保留。

如果脚本报告已有安装、清单不符或账户不匹配，请保留现有文件，核对安装版本、包内容和 Windows 账户。若提示无线助手仍在运行，请等其正常停止后再重试。

本次已核对 0.2.10 程序与源码的文件清单和 SHA-256，未进行新机安装、实际卸载或手机传输实测。详见[更新说明](releases/v0.2.10.md)。

## English

### Before you install

Version 0.2.10 ships as an MT7925 ZIP only. RTL8852CE users should refer to the [0.2.5 community preview](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5) and its [installation guide](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md#english).

- Windows 11 x64 build 26100 or later, .NET Desktop Runtime 10 x64 and PowerShell 7.
- Exactly one dedicated MediaTek MT7925 PCIe adapter matching `PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00`.
- The matching `mt7925_bringup` experimental driver already installed and working. The stock Wi-Fi driver does not meet this requirement. The dedicated adapter cannot also provide regular Wi-Fi internet access while running the experimental driver.
- A Windows account in the Administrators group. Use the same account for installation and removal. Elevate only for the scripts.

The installation script leaves the adapter driver and test-signing settings unchanged. See [hardware requirements](HARDWARE.md) (Chinese).

### Install or migrate from an older version

1. From the [0.2.10 release page](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10), download [Airdrop-for-Windows-0.2.10-MT7925-x64.zip](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip), [SHA256SUMS.txt](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/SHA256SUMS.txt) and [START-HERE.md](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/START-HERE.md). The ZIP contains the app, corresponding source for the native components, and installation and removal scripts. GitHub’s automatically generated source archives cannot be installed directly.
2. Open PowerShell 7 in the download folder and run the following command. Compare the hash with the ZIP entry in `SHA256SUMS.txt`. Stop if they differ.

   ```powershell
   Get-FileHash -Algorithm SHA256 -LiteralPath .\Airdrop-for-Windows-0.2.10-MT7925-x64.zip
   ```

3. **If an older version is installed, turn off AirDrop, exit from the system tray, wait for the radio helper to stop and use that version’s uninstaller.** For the 0.2.5 EXE installer, go to Windows **Settings → Apps → Installed apps** and uninstall **Airdrop for Windows**. See the [original instructions](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md#english). Version 0.2.10 does not support in-place upgrades.
4. Extract the entire ZIP into a new, empty folder. Keep `SHA256SUMS.txt` and `START-HERE.md` outside this folder. The script rejects files missing from the manifest.
5. Open **PowerShell 7 as administrator**, change to the extracted folder containing `runtime-manifest.json` and run the installation script.

   ```powershell
   .\scripts\install-xiatiao.ps1
   ```

6. When you see `installed`, launch **Airdrop for Windows** from the Start menu **without administrator privileges**. The script registers the radio helper, creates a Start menu shortcut and enables hidden startup at sign-in. Keep the ZIP for its removal script.

> [!IMPORTANT]
> AirDrop is on by default for new profiles. Existing profiles keep their saved setting. While AirDrop is on, files and web links from nearby devices are saved automatically without a prompt. Closing the window leaves the receiver running in the system tray. Turn off AirDrop from the tray menu when you’re done.

The default is channel 6. Only PCs configured locally for indoor use in mainland China with a specific Mac can try channel 149. The app checks the Mac’s time slots at startup and keeps the same channel throughout a transfer.

### Uninstall 0.2.10

Exit from the system tray and wait for the app and radio helper to stop. Using the original Windows account, open PowerShell 7 as administrator. Change to the folder extracted from the 0.2.10 ZIP and run the removal script.

```powershell
.\scripts\uninstall-xiatiao.ps1
```

The script removes the app under `%ProgramFiles%\XiatiaoAirDrop`, its shortcut, the startup entry and the radio helper task. Received files stay in your chosen folder. Preferences, history and runtime identity remain in `%LOCALAPPDATA%\XiatiaoAirDrop`. The script also preserves diagnostic data and the adapter driver.

If a script reports an existing installation, a manifest mismatch or an account mismatch, keep the files in place and check the installed version, package contents and Windows account. If the radio helper is still running, wait for it to stop before retrying.

We checked the file manifests and SHA-256 hashes for the 0.2.10 application and source files. We did not perform a fresh installation on a new PC, an actual uninstall or a phone transfer for this release. See the [release notes](releases/v0.2.10.md).
