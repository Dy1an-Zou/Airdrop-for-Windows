# 多网卡无线组件的来源与本地重建

Airdrop for Windows 的多网卡包使用 [NekoDrop v3.6.5](https://github.com/zheznanohana/nekodrop/releases/tag/v3.6.5) 的独立无线进程。每次运行只选一个网卡进程，由它与同版 `awdld.exe` 通过命名管道通信。`awdld.exe` 加载 `wintun.dll`。Airdrop for Windows 继续负责界面和文件收发，不需要启动 NekoDrop 的桌面端或服务。原有 MT7925 专用包和 [RTL8852CE 旧预览](RTL8852CE.md) 使用各自的组件。

## 核对下载内容

- 对应源码为 [zheznanohana/nekodrop@d54b1dfea0e7acbc4490719e24fb7d47f2474c59](https://github.com/zheznanohana/nekodrop/tree/d54b1dfea0e7acbc4490719e24fb7d47f2474c59)。
- [上游安装包](https://github.com/zheznanohana/nekodrop/releases/download/v3.6.5/nekodrop-3.6.5-setup.exe) 的 SHA-256 为 `ef189addc16479a93e9b767980e9f7a6f593d9e406b2db5f3537a0ec423ee942`。取文件只需解包，无须运行安装器。
- 解包工具取 [innoextract_win 670](https://github.com/UserUnknownFactor/innoextract_win/releases/tag/670)。`innoextract670.zip` 的 SHA-256 为 `79b69b9b1fcd98f42ccd4b245efdf6a03bcfb674ba6af482f5a46891c9ed4d14`。将 `innoextract.exe` 与 `libbz2-1.dll` 放在同一目录，给取包脚本的 `-InnoExtract` 参数传入 EXE 的绝对路径。
- 解包后，在 `tmp/nekodrop-stage/` 下查找 `radio/`、`awdl/`、`driver/` 和 `licenses/`。[RadioBundle.json](../app/src/Xiatiao/RadioBundle.json) 的 `files` 记录 6 个运行文件的 SHA-256，`firmware` 记录另行获取的 24 个固件文件及其 SHA-256。可用 [fetch-multiradio.ps1](../app/scripts/fetch-multiradio.ps1) 准备这些输入。
- [上游打包脚本](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-installer.ps1#L41-L106) 给出了编译输出与发布文件名的对应关系。[许可证清单](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-installer.ps1#L299-L325) 和[贡献说明](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/docs/CREDITS.md) 可用于核对各组件的作者与许可。

## 从源码重建

在上述 NekoDrop 提交的独立工作目录中，用 Windows x64、MSVC、Windows SDK/WDK、CMake、Ninja、Python 3、Rust 和 vcpkg 准备构建环境。先检查 [toolchain.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/toolchain.ps1)，运行 [scripts/fetch-deps.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/fetch-deps.ps1) 获取依赖，再按下表运行所需脚本。脚本路径均相对上游仓库根目录。Intel、MediaTek 和 Qualcomm 还依赖同一提交的 [radiocommon](https://github.com/zheznanohana/nekodrop/tree/v3.6.5/radiocommon)。

| 发布文件 | 源码和重建入口 | 编译输出与许可 |
| --- | --- | --- |
| `nekodrop-radio.exe` | [iwxradio](https://github.com/zheznanohana/nekodrop/tree/v3.6.5/iwxradio) · [scripts/build-radio.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-radio.ps1) | `build/iwxradio/winawdl_radio.exe`，GPL-2.0-only。Intel 移植基于 ForbiddenItlwm。 |
| `nekodrop-radio-rtl.exe` | [winawdl/radio](https://github.com/raph559/winawdl/tree/0db7031589dc2bca03c0893db341176376962047/radio) · [scripts/build-radio-rtl.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-radio-rtl.ps1) | `build/rtlradio/winawdl_radio.exe`，GPL-2.0-only。依序应用该脚本中的 PCIe 和 USB 补丁，固件内置。 |
| `nekodrop-radio-mtk.exe` | [mtkradio](https://github.com/zheznanohana/nekodrop/tree/v3.6.5/mtkradio) · [scripts/build-radio-mtk.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-radio-mtk.ps1) | `build/mtkradio/nekodrop-radio-mtk.exe`，GPL-2.0-only。保留 [mt76](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/mtradio/LICENSE.mt76) 和 [Connac3](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/mtkradio/third_party/connac3/LICENSE) 的 BSD 声明。 |
| `nekodrop-radio-qca.exe` | [qcaradio](https://github.com/zheznanohana/nekodrop/tree/v3.6.5/qcaradio) · [scripts/build-radio-qca.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-radio-qca.ps1) | `build/qcaradio/nekodrop-radio-qca.exe`，GPL-2.0-only。保留 [WCN7850 核心的 ISC 声明](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/qcaradio/third_party/wcn7850/LICENSE)。 |
| `awdld.exe` | [winawdl/awdl](https://github.com/raph559/winawdl/tree/0db7031589dc2bca03c0893db341176376962047/awdl) · [scripts/build-awdl.ps1](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-awdl.ps1) 的 `-MinGW` 参数传入 `third_party/winlibs/mingw64/bin` 的绝对路径 | `third_party/winawdl/build/awdl/awdld.exe`，GPL-3.0-or-later。脚本应用 [patch-awdl.py](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/patch-awdl.py)，上游用 MinGW-w64 GCC 16.2.0。 |
| `wintun.dll` | [Wintun 0.14.1](https://www.wintun.net/builds/wintun-0.14.1.zip) · [winawdl/scripts/fetch-wintun.ps1](https://github.com/raph559/winawdl/blob/0db7031589dc2bca03c0893db341176376962047/scripts/fetch-wintun.ps1) | 取预编译的 `bin/amd64/wintun.dll`。脚本核对 ZIP 的 SHA-256 和 WireGuard LLC 签名，预编译件许可见 `licenses/wintun.txt`。 |

### 容易取错的依赖

- [winawdl@0db7031589dc2bca03c0893db341176376962047](https://github.com/raph559/winawdl/tree/0db7031589dc2bca03c0893db341176376962047) 的 `upstream/devourer` 要按 [NekoDrop 的依赖脚本](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/fetch-deps.ps1#L97-L99) 使用 [xiaoyueRX/devourer@5392cec53545c352c12bdf42880c4941c844d592](https://github.com/xiaoyueRX/devourer/tree/5392cec53545c352c12bdf42880c4941c844d592)。递归更新所有子模块会把它换回 winawdl 默认版本。
- RTL 脚本用 `x64-windows-static`。按 [vcpkg 清单](https://github.com/raph559/winawdl/blob/0db7031589dc2bca03c0893db341176376962047/deps/vcpkg.json) 的基线 [e456309491fd875487bf02b8a0dca76c1b1b00cc](https://github.com/microsoft/vcpkg/tree/e456309491fd875487bf02b8a0dca76c1b1b00cc/ports/libusb) 获取 libusb 1.0.30 和构建工具 pkgconf。静态链接的 [libusb 许可](https://github.com/libusb/libusb/blob/v1.0.30/COPYING) 为 LGPL-2.1-or-later。
- AWDL 脚本单独初始化 [seemoo-lab/owl@da255a70f221784c836d943dd3f243bc798f223b](https://github.com/seemoo-lab/owl/tree/da255a70f221784c836d943dd3f243bc798f223b) 和它的 [radiotap-library@94984dd829a605a2d7af55241145c159607f3b30](https://github.com/radiotap/radiotap-library/tree/94984dd829a605a2d7af55241145c159607f3b30) 子模块。

## 固件与驱动

对照[上游固件目录](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/rust/crates/nekodrop-core/src/firmware.rs) 与本项目的 `RadioBundle.json`。有 `linux` 字段的文件按该路径取自 [linux-firmware@a1ebb5ad7eae3caca60b8b3db5792cf43339ba58](https://gitlab.com/kernel-firmware/linux-firmware/-/tree/a1ebb5ad7eae3caca60b8b3db5792cf43339ba58)，其余按文件名取自 [ForbiddenItlwm@96ff71e0211789239f6fbf6b64ac8e7fd22b41aa 的 itlwm/firmware](https://github.com/retropineaple/ForbiddenItlwm/tree/96ff71e0211789239f6fbf6b64ac8e7fd22b41aa/itlwm/firmware)。保留原厂声明 `iwlwifi-firmware.txt`、`mediatek-firmware.txt`、`qca-wcn7850-firmware.txt` 和 `rtlwifi-firmware.txt`。

- PCIe 使用 [driver/regproxy](https://github.com/zheznanohana/nekodrop/tree/v3.6.5/driver/regproxy) 的 MIT 授权代码。`driver/regproxy/build.ps1` 编译 UMDF 2.31 的 `winawdl_regproxy.dll` 并检查 `winawdl_regproxy.inf`。
- USB 使用 [driver/winusb/nekodrop_winusb.inf](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/driver/winusb/nekodrop_winusb.inf)（MIT）绑定 Windows 自带的 `winusb.sys`。它不使用 PCIe 代理 DLL。

[上游打包步骤](https://github.com/zheznanohana/nekodrop/blob/v3.6.5/scripts/build-installer.ps1#L124-L134) 用 StampInf 写入构建日期与版本，再用 Inf2Cat 生成目录文件。下表仅对应 v3.6.5 原包解出的未本地签名文件。

| 文件 | SHA-256 |
| --- | --- |
| `winawdl_regproxy.dll` | `085a3f2af9fd72bc4df340a4597de2d2aac8437fa3d6dd19fa7ba88aa278cd7f` |
| `winawdl_regproxy.inf` | `8cb0db988d5e4daf025699f3aee76fd44e727bf541b329d1f26f4092bdd4fd99` |
| `winawdl_regproxy.cat` | `75059d9db15839d0201dda3f47bced43961658cd244ad790d0a15e77b0cb965e` |
| `nekodrop_winusb.inf` | `4096533467ff7cef4599de21725b5ae508394e7842dea97fdb282b2315c0c234` |
| `nekodrop_winusb.cat` | `32c6669f4f7d6d31dda1f9486f7a4cfc3cfb9c184c54c2d377818a6bbefd58a5` |

本地重编译、重新生成目录或签名都可能改变摘要。重建产物需要单独验证，不能直接替换固定版本。本文只供开发者追溯与本地重建，不授予再分发许可，也不能代替对应源码、构建脚本、许可证和第三方声明。
