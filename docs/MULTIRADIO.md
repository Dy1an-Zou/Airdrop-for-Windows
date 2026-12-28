# Airdrop for Windows 多网卡实验包

多网卡版需要用 [0.2.19 源码单独构建](BUILD.md#多网卡实验包)。公开的 0.2.10 ZIP 只适用于 MT7925。**已有 MT7925 专用版的电脑请继续用原版本。** 不要覆盖安装。新网卡目前只有软件接入与离线验证，仍需用对应硬件测试。上游的实机记录不能代替 Airdrop for Windows 的实测。

## 先看电脑上是哪张卡

解压后，在安装包根目录用 PowerShell 7 运行以下命令。它只读本机设备信息，输出芯片、硬件 ID 和对应后端，不会启动无线进程。

~~~powershell
.\scripts\check-adapters.ps1
~~~

- 也可运行 `dotnet .\XiatiaoAirDrop.dll --xiatiao-adapters` 查看 JSON。`multi` 表示型号在多网卡表里，`dedicated` 只表示检测到专用驱动类型，尚未核验版本。
- `mt7925` 表示需要原有 MT7925 版。`null` 表示该硬件 ID 未列入本包。
- 同一商品名可能用不同芯片。USB 以 VID、PID 和接口号为准，Intel CNVi 还会核对子系统编号。

| 厂商 | 多网卡实验包候选 | 限制 |
| --- | --- | --- |
| Intel | AX200、AX201、AX210、AX211、BE200、BE201 | 仅接受已列出的设备和子系统组合。BE202、AX411 不继承同系列支持。 |
| MediaTek | MT7921 / RZ608、MT7922 / RZ616 | 14C3:7961、0608、7922、0616 及 0B48:7922。MT7920 使用不同固件。 |
| Realtek PCIe | RTL8852BE、RTL8852CE | 10EC:B852、B85B、C852。旧 CE 预览驱动与本包版本不同。 |
| Realtek USB | TP-Link RTL8832CU、RTL8811CU、RTL8821CU | 2357:0150、0BDA:C811、0BDA:C820。C820 只操作 MI_02，须先停用其 MI_00 蓝牙并有支持 LE 外围角色的外接蓝牙。不能同时插两块相同 VID/PID 的目标卡。 |
| 绿联 AC650 | CM448-20204、CM496-90339 | [绿联驱动页](https://www.lulian.cn/download/60.html)标题把两款列为 RTL8811CU，正文将后者写成 90334。仅 USB 硬件 ID 为 0BDA:C811 的版本走上面的 RTL8811CU 路径。尚未逐款实机验证，购买前请核实硬件版本。 |
| Qualcomm | FastConnect 7800 / WCN7850 | 仅 17CB:1107、SUBSYS_E0F7105B、REV_01 的 NCM865，须明确启用中国大陆室内配置。6900 不支持。 |

## 驱动和安装

需要 Windows 11 x64 build 26100 或更新版本、.NET Desktop Runtime 10 x64 和一块**已经绑定匹配驱动的专用网卡**。被绑定的网卡无法同时用原厂驱动上网。请保留网线或另一张普通 Wi-Fi 网卡。若电脑仅有一张日常上网的网卡，请勿为本实验替换驱动。

1. 本包使用 [NekoDrop v3.6.5](https://github.com/zheznanohana/nekodrop/releases/tag/v3.6.5) 的独立无线组件。PCIe 要求该版 `winawdl_regproxy.inf` 和匹配的 UMDF 驱动，运行账户须有“锁定内存页”权限。USB 要求同版 `nekodrop_winusb.inf` 和系统 WinUSB。须由设备维护者先完成驱动准备和签名。本包不会换绑、安装驱动、授予权限、关闭系统安全功能或重启电脑。驱动来源和固定版本见仓库 `docs/MULTIRADIO-SOURCES.md`，包内对应 `source/docs/MULTIRADIO-SOURCES.md`。
2. 保持只有一张已配置的专用卡。先退出其他无线程序，确保 NekoDropService 没有在管理它。Airdrop for Windows 直接调用无线程序，不依赖该服务或其他桌面客户端。
3. 在安装包根目录打开管理员 PowerShell 7，按顺序执行下列命令。第一条校验配套文件，第二条只读核对当前驱动，均不会启动网卡。任一检查报错时先处理提示。安装器也会复查。

~~~powershell
dotnet .\XiatiaoAirDrop.dll --xiatiao-radio-bundle-check
dotnet .\XiatiaoAirDrop.dll --xiatiao-adapter-check
.\scripts\install-xiatiao.ps1
~~~

在中国大陆室内使用时，第二条命令末尾可加 `--china-indoor`，安装脚本末尾加 `-ChinaIndoor`。Intel、MediaTek 和 Qualcomm 进程会收到 CN 地区参数。瑞昱进程不接受这个参数。未指定地区时保留上游默认值，其中 MT7921 / MT7922 固件默认 US。请按所在地的实际使用条件配置。上述 WCN7850 板型只在明确选择该室内配置时启用。

新后端的初始主信道为 6、20 MHz，WCN7850 为 149、80 MHz。界面显示主信道，MT7921 / MT7922 可能在部分时隙跟随对端信道。MT7925 专用版的自动选信道功能不会套用到这些进程。

4. 安装后以普通用户启动 Airdrop for Windows。新用户默认「每次询问」，收到邀请后 30 秒内点「接收」才会保存。在主窗口顶部或托盘菜单中可改成「始终允许」或「彻底关闭」。旧版开启的用户保留自动接收，已关闭的继续关闭。RTL8811CU 和 RTL8821CU 冷启动最多等 180 秒，可中途取消。实况照片、文件拖放、托盘与传输历史沿用桌面程序。
5. 需要卸载时，从托盘完整退出，在安装包中用管理员 PowerShell 7 运行 `.\scripts\uninstall-xiatiao.ps1`。卸载保留个人文件和设备驱动。恢复普通 Wi-Fi 需要另行恢复原厂网卡驱动。

## 实机验证

在 iPhone 上打开 Wi-Fi 和蓝牙，将 AirDrop 设为“所有人，10 分钟”。用无隐私内容的小文件分别检查首次发现、手机发给电脑、电脑发回手机、关闭再开启后重新发现。传输结束后核对文件内容。关闭后检查 `awdl0` 和本应用的防火墙规则是否已清理。未确认正常退出时，界面会提示异常。多网卡包不提供 MT7925 的独立硬件静止状态读回。

反馈时提供网卡型号、设备和子系统编号、操作系统版本及最先失败的步骤即可。请不要公开设备实例尾码、MAC、用户目录或原始日志。

## English

Use the [0.2.19 source](BUILD.md#多网卡实验包) to create this experimental Windows 11 x64 build for **one dedicated adapter**. The public 0.2.10 ZIP only handles MT7925. Keep your existing MT7925 installation. The new build does not switch drivers, sign code, grant privileges or install another desktop client. The project has not yet verified transfers on the additional adapters. Do not replace your only Wi-Fi connection for this test.

Run `.\scripts\check-adapters.ps1` in PowerShell 7 from the unpacked package, or use `dotnet .\XiatiaoAirDrop.dll --xiatiao-adapters` for JSON. These are read-only checks. A model match identifies a candidate only. The table above lists the PCI IDs and USB interfaces. Intel CNVi modules must also match the subsystem. The FastConnect 7800 profile accepts only NCM865 17CB:1107 / E0F7105B / revision 01. FastConnect 6900 is unsupported.

The matching [v3.6.5](https://github.com/zheznanohana/nekodrop/releases/tag/v3.6.5) UMDF proxy or WinUSB package must already be bound to the dedicated adapter. PCIe requires the Lock pages in memory privilege. The 0BDA:C820 USB adapter requires the MI_02 Wi-Fi function and a separate BLE peripheral adapter, with onboard MI_00 Bluetooth disabled. Keep other radio managers and NekoDropService stopped.

With .NET Desktop Runtime 10 x64 installed, use elevated PowerShell 7 to run the three commands under the installation section above, in order. The first checks files, the second checks driver identity, and the third installs the app. If using the mainland China indoor profile, add `--china-indoor` to the second command and `-ChinaIndoor` to the installer. This is required for the WCN7850 board on channel 149. Other adapters start on channel 6. MT7921/22 may follow a peer on additional slots. Without a country selection the upstream MT7921/22 firmware uses US defaults. Use settings appropriate for your location.

Start the desktop application without elevation. **New profiles start with Ask every time.** Accept within 30 seconds to save a file or link. Choose Always allow or Off in the main window or tray menu. Upgrades preserve automatic reception or Off. Test discovery, one small file each way, a clean stop and a fresh start. Closing the main window keeps your selection active in the tray. Quit from the tray before running `.\scripts\uninstall-xiatiao.ps1`. Uninstalling leaves your files and driver binding in place.
