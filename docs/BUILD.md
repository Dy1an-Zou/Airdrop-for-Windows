# 构建与打包

桌面源码版本为 [0.2.19](releases/v0.2.19.md)。[0.2.14 版本说明](releases/v0.2.14.md)保留了 MT7925 的组件背景。MT7925 的两个用户态无线程序与桌面端配套使用，构建前请核对[当前组件摘要](DEPENDENCIES.json)。[安装说明](INSTALL.md)适用于已发布的 0.2.10 ZIP，旧包的组件摘要保存在 [0.2.10 来源记录](PROVENANCE.json)中。

The current desktop source is [0.2.19](releases/v0.2.19.md#english). The MT7925 build uses the user-mode components listed in [DEPENDENCIES.json](DEPENDENCIES.json). For other adapters, check the [experimental build requirements](MULTIRADIO.md#english) and [component sources](MULTIRADIO-SOURCES.md). The [installation guide](INSTALL.md#english) applies to the older 0.2.10 ZIP.

## 桌面应用

需要 Windows x64、.NET SDK 10，以及运行时的 .NET Desktop Runtime 10 x64。当前项目没有额外 NuGet 包依赖。完整打包还需要 x64 PowerShell 7.4 或更新版本、Visual Studio 2022 的 MSVC x64 C++ 工具和 Windows SDK。以下命令从仓库根目录执行。

```powershell
dotnet build .\app\XiatiaoAirDrop.csproj -c Release
.\app\shell\build.ps1 -OutputDir .\build\app\XiatiaoAirDrop -ChecksDir .\build\app\shell-checks -CheckMutations
```

输出为 `build/app/XiatiaoAirDrop/`，中间文件在 `build/app/obj/`。只运行这个输出不能启用无线收发：高权限助手要求固定安装目录、完整包清单和指定硬件。中文和英文字典嵌入桌面程序集，软件默认中文，可通过设置中的语言选择器切换。

第二步在桌面输出下生成 `shell\XiatiaoExplorer.dll`、注册脚本、身份包清单及图标。隔离检查会创建真实的 Windows 文件选择对象，调用这份 DLL，把单选和多选文件交给临时模拟程序核对参数。它不注册菜单、不启动桌面应用，也不发送文件。可选的 `-CheckMutations` 另外检查误接受文件夹和传错文件两种错误。`shell-checks` 必须放在打包目录外。

## 多网卡实验包

在 Windows x64 上使用 PowerShell 7。先按上节构建桌面程序，并按下文准备独立的 Python 3.14 x64 嵌入版。解压 [innoextract_win 670](https://github.com/UserUnknownFactor/innoextract_win/releases/tag/670) 到 `tools/innoextract`，核对[来源、许可证及固定摘要](MULTIRADIO-SOURCES.md)。准备脚本下载已固定的上游安装器作为数据，只提取指定的无线组件、许可和驱动参考文件，不会运行安装器。重复执行时会复用校验匹配的输入。

~~~powershell
$inputs = Join-Path $PWD 'artifacts\multi'
$extract = (Resolve-Path '.\tools\innoextract\innoextract.exe').Path
.\app\scripts\fetch-multiradio.ps1 -OutputDir $inputs -InnoExtract $extract
dotnet build .\app\tests\FileInteractionChecks.csproj -c Release "-p:RadioInputRoot=$inputs"
.\app\scripts\package-xiatiao.ps1 -Backend multi -RuntimeDir $inputs -PublishDir .\build\app\XiatiaoAirDrop -PythonDir .\tools\python -OutputDir .\dist\Xiatiao-MultiRadio
dotnet .\dist\Xiatiao-MultiRadio\XiatiaoAirDrop.dll --xiatiao-radio-bundle-check
~~~

`-Installer` 可指定已下载的原始 v3.6.5 安装器。`driver/` 留在输入目录供设备维护者核对，不进入安装包。以上步骤不会启动无线进程。实际设备还需通过[多网卡安装说明](MULTIRADIO.md)中的只读驱动预检。

## AWDL 和用户态无线进程

需要 Python 3、Visual Studio C++ 工具链、Windows SDK，以及 Clang/LLD。已验证历史基线为 MSVC 14.32.31326、Windows SDK 10.0.19041.0、Clang/LLD（原构建使用 ROCm 6.2 中的 Windows 工具链）。公开入口改为显式工具链参数，不包含作者的磁盘路径。

从配置好 Visual Studio x64 开发环境的终端运行；也可以将参数替换为实际安装目录：

```powershell
python .\awdl\build_clang.py --out .\artifacts\awdl `
  --vc-root $env:VCToolsInstallDir --sdk-root $env:WindowsSdkDir `
  --sdk-version ($env:WindowsSDKVersion.TrimEnd('\')) `
  --clang (Get-Command clang.exe).Source

python .\radio\build_mt7925.py --out .\artifacts\radio `
  --vc-root $env:VCToolsInstallDir --sdk-root $env:WindowsSdkDir `
  --sdk-version ($env:WindowsSDKVersion.TrimEnd('\'))
```

两条命令均在构建后运行自身的离线检查，不操作网卡、驱动或无线传输；输出目录必须是新的。AWDL 入口包含真实序列化器对固定合成帧的比较。`radio/CMakeLists.txt` 的其他上游后端没有随本仓库打包；若使用 CMake，必须指定 `WINAWDL_MT7925_ONLY=ON`。

## 实验内核

```powershell
python .\driver\mt7925\build_driver.py --artifact-dir .\artifacts\kernel --compiler msvc --linker msvc
```

此入口查找本机 MSVC，并使用微软 NuGet 的 `10.0.26100.1` WDK/SDK 开发文件，包含受限下载和提取，总临时空间上限 2 GiB。脚本也要求 PATH 中可以找到 `clang-cl.exe` 和 `lld-link.exe`。它只生成未签名 SYS，不生成可直接投入普通电脑的驱动发行包。安装、签名及适配需独立完成；这里没有一键关闭安全设置的脚本。

## 收发引擎

请使用同一版本的 `airdrop/` 源码和 Python 3.14.8 x64 embeddable，无需额外的 pip 依赖。桌面程序通过标准输入和输出与持续运行的 `engine.py` 通信。`sender.py` 负责发现、请求确认和上传，`transfer.py` 负责编解码和接收文件落盘，`airdrop-beacon.ps1` 使用系统蓝牙接口辅助发现。

桌面应用版本由 `app/XiatiaoAirDrop.csproj` 指定。`airdrop/pyproject.toml` 保留底层协议包自己的元数据版本。

**0.2.0 历史检查：**当时的个人候选完成 48 项后端测试、4 项定向反例和本机真实 HTTPS 回环；桌面状态、临时文件复制与回收、接收集成检查通过，渲染绑定错误为 0。

随后已安装的本机 0.2.0 + 专用 MT7925 向 iPhone 发送一张图片成功，用户确认收到，运行日志记录 accepted 和 sent；此前 iPhone → Windows 照片接收另有成功确认。这些实机结果只覆盖本机组合，不能扩展为所有 Apple 设备兼容性。公开整理副本没有另行构建，也没有完成跨电脑验证。

## 完整应用打包

依赖来源与摘要见 [DEPENDENCIES.json](DEPENDENCIES.json)。自行准备以下目录：

- `PublishDir` 为本次桌面构建输出，包含上文生成的 `shell` 目录。MT7925 和多网卡打包都复用这份产物，打包脚本不会再调用编译器。
- `PythonDir`：官方便携 Python x64 解压目录，保留原 LICENSE。
- `RuntimeDir`：`awdld.exe`、`winawdl_mt7925.exe`、原样 `wintun.dll`。
- `FirmwareDir`：两份指定 MediaTek 固件及原 `LICENCE.mediatek`。

```powershell
.\app\scripts\package-xiatiao.ps1 `
  -PublishDir .\build\app\XiatiaoAirDrop `
  -PythonDir .\tools\python `
  -RuntimeDir .\artifacts\runtime `
  -FirmwareDir .\firmware `
  -OutputDir .\dist\XiatiaoAirDrop
```

打包不启动程序、网络或硬件，输出目录必须不存在。脚本保留当前受信任原生组件/固件摘要；重新构建后摘要不同会拒绝打包，需要先完成新组合的验证及摘要绑定。打包会附带完整源码树和许可证，不把仅有上游链接当作修改源码的替代。

内部程序标识和默认安装目录仍为 `XiatiaoAirDrop` / `C:\Program Files\XiatiaoAirDrop`，显示名称为「Airdrop for Windows」。

将运行目录中的文件以相对路径打成 ZIP，确保 `runtime-manifest.json` 在 ZIP 根目录。只压缩清单列出的文件和清单本身。说明文件与校验和放在包外。本轮在同一台电脑的两个输出目录重建了两个无线程序，分别得到相同的 SHA-256。尚未验证其他电脑或不同工具链的构建结果。

## 0.2.19 本地构建后的安装与文件右键菜单

[0.2.19 发布页](https://github.com/Dy1an-Zou/Airdrop-for-Windows/releases/tag/v0.2.19)提供 MT7925 x64 安装程序和完整 ZIP。新版安装器的源码和构建入口在 ZIP 的 `source/setup-0.2.19` 目录。自行构建时，请先按上文生成完整目录。下面以 MT7925 为例，多网卡版把 `$package` 改成 `.\dist\Xiatiao-MultiRadio`，并先核对[驱动、适配器和地区选项](MULTIRADIO.md)。仓库中 `app/installer` 的 0.2.5 安装器只支持对应的旧版运行包。

~~~powershell
$package = (Resolve-Path .\dist\XiatiaoAirDrop).Path
& "$package\scripts\install-xiatiao.ps1" -PackageDir $package -ValidatePackageOnly
~~~

此命令只检查包内文件与 SHA-256，不启动应用、不检查硬件、不写系统设置。新包的 `runtime-manifest.json` 含 `explorerIntegration`，校验覆盖 `shell`、六个完整静态字体、两份 OFL 许可证和 `source/app` 下的源码、`app.manifest` 及 `shell` 构建文件。旧包没有右键组件时仍可按旧流程安装。

正式安装使用同一账户的管理员 PowerShell 7。先正常退出并用旧版对应的卸载脚本移除已有安装，脚本会保留个人文件和驱动。以下命令从解压目录运行。

~~~powershell
.\scripts\install-xiatiao.ps1
~~~

安装脚本在受保护的程序目录内注册当前用户的「隔空投送」。完成后从开始菜单以普通用户身份打开 Airdrop for Windows。可右键单个文件或多选文件，在 Airdrop for Windows 里选择接收设备并确认发送。文件夹和文件夹背景没有这一命令。原生入口最多接收 256 个文件，完整命令行含结束符最多 32,767 个 UTF-16 码元，超限时不会只提交部分文件。

Windows 11 x64 已启用开发者模式时，脚本通过[外部位置身份包](https://learn.microsoft.com/windows/apps/desktop/modernize/grant-identity-to-nonpackaged-apps)注册 [IExplorerCommand](https://learn.microsoft.com/windows/apps/desktop/modernize/integrate-packaged-app-with-file-explorer)。不符合条件或无法注册包时，`menu=classic` 表示启用当前账户的经典菜单，可在「显示更多选项」中查找。脚本不会开启开发者模式、导入证书或重启资源管理器。已注册包的 COM 激活检查失败会返回错误，以免留下重复入口。

首次注册需要在安装目录创建 Windows 包元数据。安装账户的管理员进程会检查身份包、应用路径、右键命令和 COM 声明。此时 `menu=modern` 与 `comVerified=false` 表示已登记，尚未在资源管理器所用的普通用户身份下激活命令。需要修复时用同一账户的管理员终端执行 `-Action Install`。仅移除菜单可改用 `-Action Uninstall`。

从普通用户终端运行下面的 `Verify`。它会检查安装清单和实际注册项，原生模式还会激活 COM 接口，成功时返回 `comVerified=true`。

~~~powershell
$root = Join-Path $env:ProgramFiles 'XiatiaoAirDrop'
powershell.exe -NoProfile -NonInteractive -File "$root\shell\Register-Explorer.ps1" -Action Verify
~~~

若输出 `menu=modern`，还可从仓库根目录运行以下只读检查。它通过系统激活已注册的 COM 类，核对标题、提示、图标、单选、多选和文件夹状态，不调用发送命令。应用设为英文时，在下方命令末尾加上参数 `en`。资源管理器实际显示效果和手机收发需另行确认。

~~~powershell
.\build\app\shell-checks\VerifyExplorer.exe --registered $root
~~~

完整卸载时先从托盘退出 Airdrop for Windows，再从解压目录用安装账户的管理员 PowerShell 7 运行 `.\scripts\uninstall-xiatiao.ps1`。卸载脚本先撤销本软件的菜单，再移除安装文件。若发现同名菜单属于其他应用或内容已被修改，会停止处理。

## 0.2.3 单 EXE 安装器

安装器位于 `app/installer/`，使用 Windows 自带的 .NET Framework MSBuild 和 C# 编译器，目标 .NET Framework 4.8 / x64，不依赖 Inno Setup。桌面应用的 .NET Desktop Runtime 10 x64 仍是独立运行前提。

将已核验的完整 0.2.3 运行目录封装为 `payload.zip`：ZIP 根部放 `runtime-manifest.json` 及其列出的全部文件，不加外层目录和目录条目。另准备 `manifest.sha256`，保存清单原始字节的 SHA-256，编码使用 ASCII 或无 BOM 的 UTF-8。这两个文件放在同一个 payload 目录中。

从源码根目录运行，替换为实际准备好的路径：

```powershell
$payloadDir = 'C:\Build\Airdrop-for-Windows\payload'
$setupOutputDir = 'C:\Build\Airdrop-for-Windows\installer\'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\MSBuild.exe" `
  .\app\installer\Setup.csproj `
  "/p:PayloadDir=$payloadDir" "/p:OutDir=$setupOutputDir"
```

输出名为 `Airdrop-for-Windows-0.2.3-Setup-x64.exe`。`--verify <新结果文件.json>` 只校验内嵌包；`--render zh-CN <图片.png>` / `--render en <图片.png>` 只生成安装界面预览。校验或渲染通过不代表安装、更新或卸载实机通过。

安装器提供中英界面，由用户点击按钮后请求管理员确认。它检查 Windows x64 build 26100 及以上、Desktop Runtime 10 x64、唯一精确匹配的专用 MT7925，以及已配置好的固定版本实验驱动。安装程序不部署或替换驱动，不改变测试签名与其他系统安全设置。

使用原安装账户从托盘正常退出应用后，再安装或更新。更新只接受固定清单对应的指定 0.2.2 或清单完全相同的本次 0.2.3。设置、历史、运行时身份、收到的文件和已有自启动偏好保留；安装成功后不会自动启动软件，从开始菜单自行打开。卸载也保留用户数据和驱动，卸载器自身因占用而暂留的状态会单独记录。用户步骤见 [INSTALL.md](INSTALL.md)，开发接口见 `app/installer/README.md`。

## 0.2.1 界面修正验证（历史）

桌面编译成功，10 项针对改动的检查通过：框选阈值、正反向、Ctrl 增减、Shift 追加、取消恢复、禁用时取消、边缘滚动、实际控件胶囊形与鼠标焦点，以及隐藏非激活窗口中的 400ms 动态采样和中途反向连续性。检查不发送桌面鼠标或键盘输入，不启动无线。

用编译后的完整桌面目录执行 `XiatiaoAirDrop.exe --xiatiao-ui-check <输出目录>` 可运行这些离线检查。界面截图是实际 WPF 控件渲染，文件与设备名称是示例。此检查不是物理鼠标验收，也不是手机传输验收。

0.2.1 沿用已验证的无线驱动和收发引擎，该轮没有重做 iPhone 收发测试；0.2.0 的实机记录保留其原有范围。公开副本已脱敏但未另行构建。

## 0.2.2 对齐修正验证（历史）

桌面编译成功，零警告。`XiatiaoAirDrop.exe --xiatiao-render <输出目录>` 在实际 WPF 布局中检查普通窗口、窄窗口滚动条、滚动到底部及恢复普通尺寸；两个开关的右边缘差均为 0 DIP。折叠设置后顶部开关保持可见，展开后恢复对齐。检查同时生成布局截图和 `switch-alignment.json`；没有发送桌面输入。无线及文件传输后端未改变，该轮未重做手机收发验收。

## 0.2.3 验证记录（历史）

本轮已实现界面中英切换、唯一匹配网卡自动识别和单 EXE 安装 / 更新 / 卸载入口，当前结果如下：

| 检查范围 | 0.2.3 当时的结果 |
| --- | --- |
| 桌面候选编译 | 顶栏语言选择器的最终布局已重新编译，通过，0 错误、0 警告。 |
| 语言行为 | 语言偏好持久化、状态中英双向切换、用户文件名保留，共 3 项通过。 |
| 无线助手离线检查 | 49 项通过；不代表实机无线连接或驱动操作验收。 |
| 中英 WPF 离屏渲染 | 已查看两语普通、紧凑、发送和关于界面，无绑定错误；4 种展开状态下开关右边缘差均为 0 DIP，普通窗口设置区没有滚动条。 |
| 安装后端隔离样例 | 39 项通过，未执行真实系统安装 / 卸载。 |
| 安装后端定向变异 | 4 个变异全部被检查捕获。 |
| 安装器 EXE 候选构建与内嵌包校验 | 编译 0 错误、0 警告，内嵌包 199 个文件核验通过。 |
| 真实只读环境预检 | 在当前受限令牌的 `ADMIN_ACCOUNT` 检查处停止，无系统变更；不是完整环境预检通过。 |
| 实际安装 / 更新 / 卸载、新电脑、0.2.3 手机传输 | 未执行。 |

语言选择器已移至主窗口顶栏，并完成重新编译、布局复核和中英预览图更新。安装器使用「中文 / English」语言按钮，初始语言跟随系统界面语言。

原生收发组件、固件、Python 运行时和图标逐项 SHA-256 保持一致，实际接收与发送代码未改变。脱敏仅涉及离线 `receive_trial.py` 的示例名称，以及源码归档中的个人名称和构建路径，不扩大协议或硬件支持范围。

本轮只读预检没有越过管理员账户检查，不能据此声称运行时、设备、驱动及当前安装状态已全部通过现场预检。未执行实际安装 / 更新 / 卸载，现有 0.2.2 安装继续保留。

0.2.0 的 48 项后端检查、本机回环和双向图片实机记录，以及 0.2.1 / 0.2.2 的界面结果都是各自版本的历史证据，不作为 0.2.3 新增功能的验收。公开副本没有独立重建结果，新电脑安装和更广 Apple 兼容性也尚未验证。
