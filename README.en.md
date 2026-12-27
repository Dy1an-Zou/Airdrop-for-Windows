[简体中文](README.md) | **English**

<div align="center">

<img src="app/assets/xiatiao-airdrop.png" width="144" alt="Xiatiao holding a pixel-art AirDrop badge">

# Airdrop for Windows

**Send and receive files with AirDrop on Windows.**

By **Dy1an-Zou** · [**0.2.14 source update**](docs/releases/v0.2.14.md#english) · [0.2.10 experimental download](#download)

[Features](#features) · [Download](#download) · [How to use](#how-to-use) · [Hardware requirements](#hardware-requirements) · [Development and builds](#development-and-builds) · [Credits and licenses](#credits-and-licenses)

</div>

> [!IMPORTANT]
> **Requires a dedicated MT7925 adapter with the matching experimental driver already installed.**
> AirDrop is on by default for new profiles. Existing profiles keep their saved setting. While AirDrop is on, the app automatically saves files and web links from nearby devices without asking for confirmation. Closing the window leaves the receiver running in the tray. Turn off AirDrop when you’re done.
>
> [Download 0.2.10 for MT7925 x64](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) · [Install or uninstall](docs/INSTALL.md#english) · [0.2.10 release notes](docs/releases/v0.2.10.md#english) · [Earlier RTL8852CE preview](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)

Move photos from your iPhone to your PC or send files back to your iPhone.

**The 0.2.14 source update** adds Live Photo previews and automatic channel selection on MT7925. Starting in the tray skips thumbnail decoding. Long lists load only visible cards and adjacent rows. The 0.2.10 download above predates these changes. [Read the changelog and benchmarks](docs/releases/v0.2.14.md#english)

## Features

| Feature | What it does |
| --- | --- |
| Receive files | Choose your PC in the iPhone share sheet. A chime signals an incoming transfer. The main window shows the newest files when it finishes. The app saves web links as shortcuts without opening them. |
| Live Photos (0.2.14 source) | Click **Live** or press and hold the thumbnail to preview. Drag to copy both the image and MOV, or hold Alt while dragging for the image alone. |
| Send files | Select files and a nearby device. Once the recipient accepts, you can follow the transfer or cancel it. |
| File drag and drop | Drop files from Explorer to queue them, or drag received files into other apps. A successful transfer clears its batch from the queue. Failed or cancelled transfers keep their files for retry. |
| Device name and save location | Set the name nearby devices see and the folder where received files are saved. |
| System tray and startup | Start hidden at sign-in and keep running in the tray after closing the window. |
| File management | Drag a selection rectangle from empty space, use Ctrl / Shift for multiple selection or Ctrl+A to select all, and scroll automatically near the edges. Right-click to open, locate, copy, remove a record, or move a file to the Recycle Bin. |
| Connection status | See the actual startup steps as they run. Switches include animated transitions. |
| Chinese and English interface | Switch languages immediately and keep your preference. Status and help text update with it. File names stay unchanged. |

Removing a record or clearing the history leaves the original files in place. Moving files to the Recycle Bin requires confirmation. If the destination does not support the Recycle Bin, the app keeps the files.

## Interface preview

These images show the 0.2.3 WPF interface with sample files and device names. The incoming transfer panel looks different in 0.2.10 because the receiver now accepts files automatically.

**Main window**

![Connection settings, incoming transfers and received files in the main window](docs/images/main-en.png)

**Send window**

![Selected files and nearby devices in the send window](docs/images/send-en.png)

## Download

[Airdrop-for-Windows-0.2.10-MT7925-x64.zip](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) includes the app, corresponding source for the native components, and installation and removal scripts. The [release page](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10) also provides `SHA256SUMS.txt` and `START-HERE.md`. There is no EXE installer for this release.

1. If an older version is installed, turn off AirDrop, exit from the system tray and follow its [original removal instructions](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md#english). Version 0.2.10 does not support in-place upgrades. Your received files and preferences are preserved.
2. Verify the ZIP and extract it into an empty folder. Open PowerShell 7 as administrator and run `.\scripts\install-xiatiao.ps1` from the extracted folder. The script does not install the adapter driver.
3. Launch **Airdrop for Windows** from the Start menu without administrator privileges. Keep the ZIP for its removal script.

See the [installation guide](docs/INSTALL.md#english) for details. RTL8852CE users can find the [0.2.5 community preview](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5) and its [prerequisites](docs/RTL8852CE.md) separately. The project has yet to test that preview on physical RTL hardware.

## How to use

These steps assume the dedicated adapter, driver, and complete runtime environment are already configured.

### iPhone → Windows

1. Open Airdrop for Windows, choose a device name and save location, then check that AirDrop is on.
2. Enable Wi-Fi and Bluetooth on the iPhone, select a photo or file, and choose **Share → AirDrop**.
3. Select your PC. The Windows app accepts the transfer automatically, shows progress and displays the received files when the transfer finishes.

### Windows → iPhone

1. Enable Wi-Fi and Bluetooth on the iPhone, set AirDrop to **Everyone for 10 Minutes**, and keep the device unlocked.
2. In the Windows app, choose **Send files (发送文件)**, add your files, and select the discovered iPhone.
3. Choose **Send (发送)** and accept the transfer on the iPhone. The window displays the transfer status.

If the device does not appear, keep its AirDrop screen open and search again. Closing the main window hides the app in the system tray. To stop it completely, choose **Exit (退出)** from the tray menu.

## What has been verified

On one MT7925 PC, we verified automatic channel switching, Live Photo pairing and MOV decoding with 0.2.14. Idle private memory fell from 146.6 MiB on 0.2.13 to 71.7 MiB. See the [benchmark details](docs/releases/v0.2.14.md#english). We did not measure end-to-end wireless speed with a phone or test installation and removal on a fresh PC.

Dropping folders, Contacts Only, verification-code pairing and 30-day temporary contacts remain unsupported. See the [0.2.10 release notes](docs/releases/v0.2.10.md) and [earlier RTL validation record](docs/RTL8852CE-VALIDATION.md).

## Hardware requirements

- **Windows 11 x64, build 26100 or later**, with .NET Desktop Runtime 10 x64.
- **One dedicated MediaTek MT7925 PCIe adapter** matching `PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00`.
- The matching experimental driver and test-signing environment already configured. The dedicated adapter cannot also provide regular Wi-Fi internet access while using this driver. See [hardware requirements](docs/HARDWARE.md) (Chinese).

The default is 2.4 GHz channel 6. On PCs configured for indoor use in mainland China, 0.2.14 chooses between channel 6 and 5 GHz channel 149 using the time slots available to nearby devices. It switches only while idle. The 0.2.10 download checks a specific Mac at startup.

## Development and builds

On Windows x64 with .NET SDK 10, run the following command to build the desktop app.

```powershell
dotnet build .\app\XiatiaoAirDrop.csproj -c Release
```

A working installation also needs the protocol engine, wireless backend, firmware, and matching driver. See [BUILD.md](docs/BUILD.md) for build instructions, and [DEPENDENCIES.json](docs/DEPENDENCIES.json) and [PROVENANCE.json](docs/PROVENANCE.json) for component versions and origins.

| Directory | Contents |
| --- | --- |
| `app/` | Windows interface, system tray, wireless helper, packaging scripts, and UI assets. |
| `airdrop/` | Python device discovery, file reception, and sending engine. |
| `awdl/`, `radio/`, `driver/mt7925/` | AWDL protocol support, the userspace radio process, and the experimental MT7925 driver. |
| `upstream/owl/` | The OWL and Radiotap source used by the project. |
| `artwork/` | Editable, layered source for the approved icon. |
| `docs/` | Build, hardware, provenance, and dependency documentation. |

Settings, transfer history, and runtime identity files are stored in `%LOCALAPPDATA%\XiatiaoAirDrop` and are not part of the source repository. Received files are saved to the folder selected by the user.

## Credits and licenses

We thank the following projects and contributors.

| Project | Contribution |
| --- | --- |
| [winawdl · Raphaël Richaud](https://github.com/raph559/winawdl) | Windows AirDrop foundations and sending code. |
| [OWL · SEEMOO / TU Darmstadt](https://github.com/seemoo-lab/owl) | AWDL protocol implementation. |
| [omdrop · Brent Kearney](https://github.com/brentkearney/omdrop-plugin) | AirDrop reception engine. |
| [mt76 · OpenWrt / MediaTek](https://github.com/openwrt/mt76) | Reference implementation for the MT7925 port. |
| [Uiverse / Galaxy](https://github.com/uiverse-io/galaxy) | UI components. Original materials, author credits, and licenses are retained in `app/design-sources/` and `app/licenses/`. |

Desktop integration and this project's modifications are by **Dy1an-Zou**. Components are separately licensed under MIT, GPL-2.0-only, GPL-3.0-or-later, BSD-3-Clause-Clear, ISC, and other applicable licenses. The desktop code's MIT license does not cover the entire repository. See [LICENSE](LICENSE) and the [third-party notices](app/licenses/THIRD-PARTY-NOTICES.md) for the license map and original author credits.

AirDrop, Apple, iPhone, and Mac are trademarks of Apple Inc. This is an independent third-party project, with no affiliation, sponsorship, or endorsement from Apple Inc. Artwork and trademarks are not covered by the code's MIT license. See [ARTWORK.md](app/design-sources/ARTWORK.md) for asset provenance.
