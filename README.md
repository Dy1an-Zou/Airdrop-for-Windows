**简体中文** | [English](README.en.md)

<div align="center">

<img src="app/assets/xiatiao-airdrop.png" width="144" alt="虾条抱着 AirDrop 像素徽章">

# Airdrop for Windows

**在 Windows 上，用熟悉的 AirDrop 收发文件。**

作者 **Dy1an-Zou** · [**0.2.14 源码更新**](docs/releases/v0.2.14.md) · [0.2.10 实验预览安装包](#安装包)

[功能](#能做什么) · [安装包](#安装包) · [使用方式](#怎么用) · [硬件要求](#需要什么硬件) · [开发与构建](#开发与构建) · [来源与许可](#来源与许可)

</div>

> [!IMPORTANT]
> **需要已配置匹配实验驱动的专用 MT7925 网卡。**
> 首次使用时 AirDrop 默认开启，已有配置会沿用上次的开关状态。开启后，电脑会自动保存附近设备发来的文件和网页链接，无需逐次确认。关闭窗口后仍会在托盘接收，不用时请关闭 AirDrop。
>
> [下载 0.2.10 MT7925 x64 安装包](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) · [安装与卸载](docs/INSTALL.md) · [0.2.10 更新说明](docs/releases/v0.2.10.md) · [RTL8852CE 旧版预览](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)

把 iPhone 里的照片传到电脑，或把电脑里的文件发回 iPhone。

**0.2.14 源码新增**实况照片预览和 MT7925 自动选信道。托盘启动时不再预读整份历史的缩略图，长列表只加载可见卡片和相邻行。这些改动尚未包含在上方的 0.2.10 安装包中。[查看中英更新日志和性能实测](docs/releases/v0.2.14.md)

## 能做什么

| 功能 | 使用体验 |
| --- | --- |
| 接收文件 | 在 iPhone 分享菜单中选择电脑。接收开始时会响起提示音，完成后主窗口会显示最新文件。网页链接保存为快捷方式，不会自动打开。 |
| 实况照片（0.2.14 源码） | 点击「实况」或按住缩略图预览。拖出时复制照片和 MOV 两个原件，按住 Alt 拖出只取照片。 |
| 发送文件 | 选择本机文件和附近设备，对方同意后开始传输，可查看进度或取消。 |
| 文件拖放 | 从资源管理器拖入待发送文件，或把已接收的文件拖到其他应用。发送成功后本次文件自动移出队列，失败或取消时保留。 |
| 自定义名称与保存位置 | 设置附近设备看到的名称，以及收到文件的存放文件夹。 |
| 托盘与自启动 | 登录时隐藏启动，关闭窗口后继续在托盘运行。 |
| 文件管理 | 拖动框选，支持 Ctrl / Shift 多选、Ctrl+A 全选和边缘自动滚动。右键可打开、定位、复制、移除记录或移到回收站。 |
| 运行状态 | 显示连接开启过程中的实际阶段，开关带过渡动画。 |
| 中英界面 | 支持中文 / English 即时切换并保存偏好，状态与提示随之更新，用户文件名保持原样。 |

「移除记录」和「清空记录」只整理列表，原文件会保留。「移到回收站」会再次确认。目标位置不支持回收站时，软件会保留原文件。

## 界面预览

以下图片来自 0.2.3，使用示例文件和设备名称。0.2.10 已改为自动接收，来件界面与图中有所不同。

**主窗口**

![主窗口的连接设置、来件和已接收文件](docs/images/main.png)

**发送窗口**

![发送窗口中的文件与附近设备](docs/images/send.png)

## 安装包

[Airdrop-for-Windows-0.2.10-MT7925-x64.zip](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) 包含程序、原生组件对应源码、安装和卸载脚本。[发布页](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10) 另附 `SHA256SUMS.txt` 和 `START-HERE.md`。本版没有 EXE 安装器。

1. 如已安装旧版，请先关闭 AirDrop，再从托盘退出，按[旧版说明](https://github.com/Dy1an-Zou/Airdrop-for-Windows/blob/v0.2.5/docs/INSTALL.md)卸载原程序。0.2.10 不支持覆盖安装。已接收的文件和个人设置会保留。
2. 校验 ZIP 后将其解压到空文件夹。以管理员身份打开 PowerShell 7，在解压根目录运行 `.\scripts\install-xiatiao.ps1`。脚本不会安装网卡驱动。
3. 从开始菜单以普通权限打开 **Airdrop for Windows**。请保留 ZIP，卸载时需要其中的脚本。

详细步骤见[安装与卸载](docs/INSTALL.md)。RTL8852CE 用户请查看 [0.2.5 社区预览](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)和[准备指南](docs/RTL8852CE.md)。该预览仍未经过 RTL 实机验证。

## 怎么用

以下操作适用于已经配置好专用网卡、驱动和完整运行环境的电脑。

### iPhone → Windows

1. 在 Windows 上打开 Airdrop for Windows，设置电脑名称和保存位置，确认 AirDrop 已开启。
2. 在 iPhone 上开启 Wi-Fi 和蓝牙，选择照片或文件，点「分享 → AirDrop」。
3. 选择电脑，Windows 会自动接收并显示进度。完成后即可在主窗口查看文件。

### Windows → iPhone

1. 在 iPhone 上开启 Wi-Fi 和蓝牙，将 AirDrop 设为「所有人，10 分钟」，保持设备解锁。
2. 在 Windows 软件中点「发送文件」，添加文件并选择发现的 iPhone。
3. 点「发送」，在 iPhone 上同意接收。窗口会显示传输状态。

找不到设备时，可以保持 iPhone 的 AirDrop 页面打开，再重新搜索。需要完全停止程序时，在托盘菜单中选择「退出」。

## 已验证到哪一步

0.2.14 已在一台 MT7925 电脑上验证自动换信道、实况照片配对和 MOV 解码。与 0.2.13 相比，托盘空闲时的私有内存从 146.6 MiB 降至 71.7 MiB。测试条件和适用范围见[实测记录](docs/releases/v0.2.14.md)。本轮未测手机端到端传输速度或新机安装与卸载。

暂不支持拖入文件夹、「仅限联系人」、验证码配对和 30 天临时联系人。更多信息见 [0.2.10 更新说明](docs/releases/v0.2.10.md)和 [RTL 历史验证记录](docs/RTL8852CE-VALIDATION.md)。

## 需要什么硬件

- **Windows 11 x64**，系统构建 26100 及以上，已安装 .NET Desktop Runtime 10 x64。
- **一块专用 MediaTek MT7925 PCIe 网卡**，硬件 ID 精确匹配 `PCI\VEN_14C3&DEV_7925&SUBSYS_60001A3B&REV_00`。
- 已配置匹配的实验驱动和测试签名环境。专用网卡运行实验驱动时无法同时用于普通 Wi-Fi 联网。详见[硬件要求](docs/HARDWARE.md)。

默认使用 2.4 GHz 信道 6。已配置中国大陆室内模式时，0.2.14 会在空闲时根据附近设备的可用时隙选择信道 6 或 5 GHz 信道 149，传输期间不换信道。0.2.10 安装包仅在启动时检查指定的 Mac。

## 开发与构建

在 Windows x64 上安装 .NET SDK 10 后，可以先构建桌面程序。

```powershell
dotnet build .\app\XiatiaoAirDrop.csproj -c Release
```

完整运行还需要协议引擎、无线后端、固件和对应驱动。详细入口见 [BUILD.md](docs/BUILD.md)，组件版本与来源见 [DEPENDENCIES.json](docs/DEPENDENCIES.json) 和 [PROVENANCE.json](docs/PROVENANCE.json)。

| 目录 | 内容 |
| --- | --- |
| `app/` | Windows 窗口、托盘、无线助手、打包脚本和界面资源。 |
| `airdrop/` | Python 文件发现、接收与发送引擎。 |
| `awdl/`、`radio/`、`driver/mt7925/` | AWDL 协议、用户态无线进程与 MT7925 实验驱动。 |
| `upstream/owl/` | 使用到的 OWL 与 Radiotap 源码。 |
| `artwork/` | 已确认图标的可编辑分层原稿。 |
| `docs/` | 构建、硬件、来源与依赖说明。 |

设置、历史记录和运行时身份保存在 `%LOCALAPPDATA%\XiatiaoAirDrop`，不属于源码仓库。接收文件保存在用户选择的位置。

## 来源与许可

感谢以下项目和作者提供的基础工作。

| 项目 | 用途 |
| --- | --- |
| [winawdl · Raphaël Richaud](https://github.com/raph559/winawdl) | Windows AirDrop 基础与发送代码。 |
| [OWL · SEEMOO / TU Darmstadt](https://github.com/seemoo-lab/owl) | AWDL 协议实现。 |
| [omdrop · Brent Kearney](https://github.com/brentkearney/omdrop-plugin) | AirDrop 接收引擎。 |
| [mt76 · OpenWrt / MediaTek](https://github.com/openwrt/mt76) | MT7925 移植参考。 |
| [Uiverse / Galaxy](https://github.com/uiverse-io/galaxy) | 界面组件。原始素材、作者与许可保存在 `app/design-sources/` 和 `app/licenses/`。 |

桌面整合及本项目修改作者为 **Dy1an-Zou**。仓库内各组件分别遵循 MIT、GPL-2.0-only、GPL-3.0-or-later、BSD-3-Clause-Clear、ISC 等许可。桌面代码的 MIT 授权不覆盖整个仓库。完整对应关系与原作者署名见 [LICENSE](LICENSE) 和 [第三方说明](app/licenses/THIRD-PARTY-NOTICES.md)。

AirDrop、Apple、iPhone 和 Mac 是 Apple Inc. 的商标。项目为独立第三方实现，与 Apple Inc. 无隶属、赞助或认可关系。图形与商标不包含在代码的 MIT 授权中，素材来源见 [ARTWORK.md](app/design-sources/ARTWORK.md)。
