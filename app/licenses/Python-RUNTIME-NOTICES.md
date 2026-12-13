# Python 运行环境来源与许可

随本应用提供的是 Python Software Foundation 官方 Python 3.14.8 Windows x64 embeddable package，2026-09-30 发布的稳定维护版。不是安装器，不注册系统 PATH，不包含 pip。

- 官方发布页：https://www.python.org/downloads/release/python-3148/
- 原始下载：https://www.python.org/ftp/python/3.14.8/python-3.14.8-embed-amd64.zip
- 官网 SHA-256：a93abe456ab01bd96d7a085b3cdb6566b3063f4241360d114142fbdb07f0a310
- 原始压缩包 12,601,679 字节；展开 37 个文件、24,405,990 字节。
- Python 目录中的 LICENSE.txt 与 licenses/Python-3.14.8-LICENSE.txt 均保留官方原文，含 PSF、历史许可与 Windows 聚合依赖条款。
- Python-3.14.8-Doc-license.rst 保留同版本官方完整许可章节；Python-3.14.8-SBOM.spdx.json 是该二进制的官方组件清单，不能将其中全部条目自动理解为正在使用的功能。
- OpenSSL 3.5.9、Expat 2.8.5、HACL*、mpdecimal 4.0.0、zlib-ng 2.2.4 与 XZ 5.2.5 的补充许可见 Python-* 文件，来源和散列记录于 python-dependency-license-sources.json。OpenSSL 官方该版本根目录没有独立 NOTICE 文件，保留其 LICENSE.txt 与 Python 官方许可章节。

Microsoft VC runtime 的分发限制仅适用于该 Microsoft 组件，保留在官方 LICENSE.txt 对应章节；不把它重新声明为 PSF 或 MIT。XZ 此处是 Python 的 liblzma 依赖；没有附带 XZ 的 GPL 命令行工具或脚本。

原始工具目录保持官方内容。应用包装可在自己的 python314._pth 副本中添加 ../receiver，以加载随包接收模块；该应用路径配置不修改 CPython 二进制。最终包的逐文件清单记录配置后的哈希。新编写或修改的接收模块以应用提供的实际源码为准，不宣称由 Python Software Foundation 编写。
