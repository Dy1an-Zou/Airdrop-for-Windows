<p align="right"><strong>简体中文</strong> · <a href="README.en.md">English</a></p>

[![Airdrop for Windows 0.2.19　iPhone 相册里的虾条，出现在 Windows 收件区。右下角是收到新邀请时的确认窗口。](docs/images/receive.webp)](docs/images/main.png)

<div align="center">

**iPhone 点分享，Windows 点右键。**<br>用隔空投送互传照片、视频和文件。

[**更新记录**](docs/releases/v0.2.19.md) · [核对网卡](#我的电脑能用吗) · [构建指南](docs/BUILD.md) · [旧版下载](#旧版下载)

</div>

> **[下载 0.2.19 安装程序（Windows x64）](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64-Setup.exe)** · [安装说明与校验值](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.19)
>
> 实验预览版仅适用于已配置 r36 实验驱动的专用 MT7925 PCIe。安装程序不安装网卡驱动。绿联 CM448 不适用。

## 从 iPhone 发到电脑

在 iPhone 上打开 Wi‑Fi 和蓝牙，选中照片，点**分享 → 隔空投送**，再选电脑名。第一次使用时，电脑默认**每次询问**。点「接收」，这一批照片就会按发送设备和时间归到一起。

- **看实况照片**　点「实况」或按住缩略图。拖出时会一起复制照片和 MOV 原件，按住 <kbd>Alt</kbd> 拖出只取静态照片。
- **一次取走整批**　把「拖走全部」拖到文件夹或其他应用。也可以框选，或按住 <kbd>Ctrl</kbd> / <kbd>Shift</kbd> 多选。
- **接收网页链接**　从浏览器分享网址，Windows 会保存为快捷方式，收到时不会自动打开。

在主窗口顶部或托盘菜单里，可以随时切换接收方式。

- **每次询问**　点「接收」才保存。点「拒绝」、关掉邀请或 30 秒未回应，都会拒收。
- **始终允许**　自动保存附近设备发来的文件和链接。
- **彻底关闭**　停止发现、接收和发送。重启后仍保持关闭。

只关主窗口，应用会留在托盘，接收方式不变。从旧版升级时，原来开启的用户会沿用「始终允许」，原来关闭的继续关闭。

## 从电脑发回 iPhone

在资源管理器里选中文件，右键点**隔空投送**，选中附近的 iPhone，在手机上接受。下面发回去的是另一张照片，虾条已经戴上了墨镜。

[![深色模式下，Windows 发送面板已选中 Xiatiao.jpg。右边是 iPhone 收到的墨镜虾条。](docs/images/return.webp)](docs/images/send.png)

文件也可以拖进窗口再选设备，或直接拖到左侧的设备名上发起投送。找不到 iPhone 时，保持手机解锁，将隔空投送设为「所有人，10 分钟」，再刷新附近设备。右键菜单里找不到入口时，看看「显示更多选项」。[右键菜单与快捷键](docs/releases/v0.2.16.md)

**0.2.19 改进了送达提示。** 如果上传完成但没收到对方的回执，程序会显示「已上传，送达状态未知」。先看看手机有没有收到，再决定是否重发。取消草稿会清空文件和收件设备，下一次发送只带上新选的文件。[查看全部 10 项修复](docs/releases/v0.2.19.md)

<details>
<summary><strong>视图、主题和文件管理</strong></summary>

- 在「设置」里更改电脑名、保存位置、开机启动和界面语言。主题可以跟随系统，或固定为浅色、深色。
- 用 <kbd>Ctrl</kbd> + <kbd>1</kbd> 到 <kbd>4</kbd> 切换三种缩略图大小和列表视图。侧栏可以按照片、视频、文件或链接筛选。
- <kbd>Delete</kbd> 只移除记录，原文件保留。<kbd>Shift</kbd> + <kbd>Delete</kbd> 会先确认，再移到回收站。
- 文件夹请先压缩。暂不支持「仅限联系人」、验证码配对和 30 天临时联系人。

[浅色主窗口](docs/images/main.png) · [深色发送面板](docs/images/send.png) · [截图说明](docs/images/README.md)

</details>

## 我的电脑能用吗

需要 **Windows 11 x64（内部版本 26100 或更高）** 和 **.NET Desktop Runtime 10 x64**。专用网卡运行实验驱动时无法同时连接普通 Wi‑Fi，请用网线或另一张网卡上网。安装脚本不会替换网卡驱动。

| 网卡 | 适配进度 |
| --- | --- |
| MT7925 PCIe | 已有特定配置的 iPhone 双向传图记录。[核对硬件 ID 和驱动](docs/HARDWARE.md) |
| 绿联 CM448 USB | 实验适配，尚未实机验证。购买前请核对 RTL8811CU 和 `0BDA:C811`，还需[匹配的 WinUSB 驱动](docs/MULTIRADIO.md#驱动和安装)。 |
| 其他型号 | 多网卡实验版已接入部分 Intel、联发科、瑞昱和高通型号，仍待实机验证。[查看完整清单](docs/MULTIRADIO.md#先看电脑上是哪张卡) |

## 获取 0.2.19

[双击安装（EXE）](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64-Setup.exe) · [脚本安装（ZIP）](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.19/Airdrop-for-Windows-0.2.19-MT7925-x64.zip) · [安装、卸载与校验](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.19)

两种安装方式包含同一套程序，任选一种。请先[核对网卡和驱动](docs/HARDWARE.md)。从旧版升级时，请先在托盘中退出并按原版本的方式卸载，接收文件和设置会保留。

如需从源码构建，装好 .NET SDK 10 后，在仓库根目录执行以下命令。

```powershell
dotnet build .\app\XiatiaoAirDrop.csproj -c Release
```

从源码构建还需准备协议引擎、无线组件和固件，并单独编译右键菜单。预编译的 MT7925 安装包已包含这些组件，网卡驱动需另行配置。请按硬件选择 [MT7925 构建步骤](docs/BUILD.md) 或 [多网卡实验版](docs/BUILD.md#多网卡实验包)。

### 旧版下载

**[0.2.10 实验包](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.10) 仅适用于匹配的专用 MT7925。** 开启后会自动保存附近设备发来的文件和网页链接，关窗后仍在托盘接收。此包没有上图的「每次询问」和资源管理器右键发送功能。

[下载 0.2.10 x64 ZIP](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/download/v0.2.10/Airdrop-for-Windows-0.2.10-MT7925-x64.zip) · [校验、安装与卸载](docs/INSTALL.md) · [RTL8852CE 旧预览](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.5)

## 项目与致谢

[桌面应用](app/) · [收发引擎](airdrop/) · [AWDL](awdl/) · [无线组件](radio/) · [MT7925 驱动](driver/mt7925/) · [虾条图标](artwork/)

桌面整合与项目修改由 **Dy1an-Zou** 完成。感谢 [winawdl](https://github.com/raph559/winawdl)、[OWL](https://github.com/seemoo-lab/owl)、[omdrop](https://github.com/brentkearney/omdrop-plugin)、[mt76](https://github.com/openwrt/mt76)、[NekoDrop](docs/MULTIRADIO-SOURCES.md) 和 [Uiverse / Galaxy](https://github.com/uiverse-io/galaxy) 的作者与贡献者。

各组件分别授权，详见 [许可清单](LICENSE)、[第三方署名](app/licenses/THIRD-PARTY-NOTICES.md)和[图形来源](app/design-sources/ARTWORK.md)。本项目由第三方独立开发，与 Apple Inc. 无隶属关系，未获其赞助或认可。AirDrop、Apple、iPhone 和 Mac 是 Apple Inc. 的商标。
