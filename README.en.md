<p align="right"><a href="README.md">简体中文</a> · <strong>English</strong></p>

[![Airdrop for Windows 0.2.19. Xiatiao’s Live Photo appears in the Windows inbox. The notification shows an incoming AirDrop request.](docs/images/receive-en.webp)](docs/images/main-en.png)

<div align="center">

**Tap Share on iPhone. Right-click on Windows.**<br>AirDrop photos, videos and files both ways.

[**Changes**](docs/releases/v0.2.19.md#english) · [Hardware](#will-it-work-on-my-pc) · [Build](docs/BUILD.md) · [Older ZIP](#older-downloads)

</div>

> **[Download 0.2.19 Setup for Windows x64](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64-Setup.exe)** · [Installation and checksums](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.19)
>
> This experimental preview requires a dedicated MT7925 PCIe with the matching r36 driver already configured. It does not install drivers or support the UGREEN CM448.

## From iPhone to Windows

Turn on Wi‑Fi and Bluetooth on your iPhone. Select your photos, tap **Share → AirDrop** and choose your PC. New profiles default to **Ask every time**. Click **Accept** on Windows to save the batch. The inbox groups files by sender and transfer.

- **Preview a Live Photo.** Click **Live** or hold the thumbnail. Drag it out to copy both the original photo and MOV. Hold <kbd>Alt</kbd> while dragging to copy just the still.
- **Take the whole batch.** Grab **Drag all** and drop the batch into a folder or another app. Use a selection box, <kbd>Ctrl</kbd> or <kbd>Shift</kbd> to pick a subset.
- **Keep a link for later.** Share a URL from your browser. Windows saves a shortcut without opening the page.

Change how you receive files at the top of the main window or from the tray menu.

- **Ask every time** saves files only when you click **Accept**. Declining, closing the request or waiting 30 seconds rejects it.
- **Always allow** automatically saves files and links from nearby devices.
- **Off** stops discovery, sending and receiving. It stays off after a restart.

Closing the window leaves the app running in the tray. Upgrades preserve the old setting. If reception was on, you keep **Always allow**. If it was off, it stays off.

## From Windows back to iPhone

Select a file in File Explorer, right-click it, choose **AirDrop**, select an iPhone and accept on the phone. This time we’re sending a different shot of Xiatiao, sunglasses and all.

[![The dark Windows send panel with Xiatiao.jpg selected. The iPhone shows the photo of Xiatiao wearing sunglasses.](docs/images/return-en.webp)](docs/images/send-en.png)

Drop files into the window to choose a device, or onto a device in the sidebar to start a transfer immediately. If the iPhone is missing, keep it unlocked, set AirDrop to **Everyone for 10 Minutes** and refresh the device list. If the command is missing in Explorer, check **Show more options**. [Explorer integration and shortcuts](docs/releases/v0.2.16.md#english)

**0.2.19 distinguishes an upload from a confirmed delivery.** If the receipt never arrives, you’ll see “Uploaded. Delivery unconfirmed.” Check the phone before sending again. Cancelling a draft clears both the selection and the recipient. [See all 10 fixes](docs/releases/v0.2.19.md#english)

<details>
<summary><strong>Views, appearance and file management</strong></summary>

- Change the computer name, save folder, startup preference, language and theme in Settings. Follow the system theme or choose light or dark mode.
- Press <kbd>Ctrl</kbd> + <kbd>1</kbd> through <kbd>4</kbd> to switch between three thumbnail sizes and a list. Filter by photos, videos, files or links in the sidebar.
- <kbd>Delete</kbd> removes a history entry and keeps the file. <kbd>Shift</kbd> + <kbd>Delete</kbd> asks before moving files to the Recycle Bin.
- Zip folders first. Contacts Only, code pairing and 30-day temporary contacts are currently unavailable.

[Light inbox](docs/images/main-en.png) · [Dark send panel](docs/images/send-en.png) · [About the screenshots](docs/images/README.md#english)

</details>

## Will it work on my PC?

You need **Windows 11 x64 (build 26100 or later)** and **.NET Desktop Runtime 10 x64**. The dedicated adapter cannot provide regular Wi‑Fi while it runs the experimental driver. Keep Ethernet or a second Wi‑Fi adapter for internet access. The app installer leaves network drivers untouched.

| Adapter | Project status |
| --- | --- |
| MT7925 PCIe | An earlier build transferred iPhone photos both ways on one [specific adapter and driver](docs/HARDWARE.md). |
| UGREEN CM448 USB | Experimental and unverified. Check for RTL8811CU and `0BDA:C811` before buying. Requires the [matching WinUSB driver](docs/MULTIRADIO.md#english). |
| Other models | The experimental build includes selected Intel, MediaTek, Realtek and Qualcomm adapters. Hardware testing is pending. [Check device IDs](docs/MULTIRADIO.md#先看电脑上是哪张卡) |

## Get 0.2.19

[Setup EXE](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64-Setup.exe) · [Scripted installation ZIP](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64.zip) · [Installation, removal and checksums](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.19)

Both downloads contain the same application. Choose one and [check your adapter and driver](docs/HARDWARE.md) first. Exit from the tray and use the previous version's uninstaller before upgrading. Settings and received files are preserved.

To build the desktop application from source, install .NET SDK 10 and run this from the repository root.

```powershell
dotnet build .\app\XiatiaoAirDrop.csproj -c Release
```

Source builds also need the protocol engine, radio components, firmware and a separate build of the Explorer command. The MT7925 installer includes these components. Configure the driver separately. Follow the [MT7925 build guide](docs/BUILD.md) or the [multi-adapter build guide](docs/BUILD.md#多网卡实验包) for your hardware.

### Older downloads

**The [0.2.10 preview](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10) requires the matching dedicated MT7925.** When enabled, it automatically saves files and links from nearby devices, even after you close the window. It predates the **Ask every time** mode and the File Explorer command shown above.

[Download 0.2.10 x64 ZIP](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) · [Verify, install or remove](docs/INSTALL.md#english) · [Legacy RTL8852CE preview](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)

## Project and credits

[Desktop app](app/) · [Transfer engine](airdrop/) · [AWDL](awdl/) · [Radio](radio/) · [MT7925 driver](driver/mt7925/) · [Xiatiao artwork](artwork/)

Desktop integration and project modifications by **Dy1an-Zou**. Thanks to the authors and contributors of [winawdl](https://github.com/raph559/winawdl), [OWL](https://github.com/seemoo-lab/owl), [omdrop](https://github.com/brentkearney/omdrop-plugin), [mt76](https://github.com/openwrt/mt76), [NekoDrop](docs/MULTIRADIO-SOURCES.md) and [Uiverse / Galaxy](https://github.com/uiverse-io/galaxy).

Components have separate licenses. See the [license map](LICENSE), [third-party notices](app/licenses/THIRD-PARTY-NOTICES.md) and [artwork credits](app/design-sources/ARTWORK.md). This independent implementation is unaffiliated with Apple Inc. and has no sponsorship or endorsement from Apple. AirDrop, Apple, iPhone and Mac are trademarks of Apple Inc.
