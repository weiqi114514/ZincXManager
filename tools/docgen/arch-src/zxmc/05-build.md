# 第 5 章 构建与产物

这一章说清客户端打出来是什么形态、各平台差在哪、版本号以哪一处为准。

## 5.1 构建产物 {#s-5-1}

客户端交付形态是单文件可执行程序，加三个原生库。

| 产物 | 位置 | 形态 |
| --- | --- | --- |
| 可执行文件 | `_pack\.work\publish\ZXMC-win-x64\` | NativeAOT 单文件 |
| 安装包 | `_pack\out\<版本>\` | `ZincXManagerClient-<版本>-x64.msi` |
| 便携包 | `_pack\out\<版本>\` | `ZincXManagerClient-<版本>-win-x64-portable.zip` |
| 桌面交付目录 | `_pack\Fastout\3-客户端 ZXMC\` | 五个文件，只存最新 |

平台目标（RID 表）在 `_pack-zip.ps1:14`，产品与 AOT 开关在 `:32-48`。单文件由 `PublishAot=true` 决定，见 `ZincXManagerClient\ZincXManagerClient.csproj:15`。

三个原生库折不进单文件，必须与主程序同目录：`libSkiaSharp.dll`、`av_libglesv2.dll`、`libHarfBuzzSharp.dll`。见 `ZincXManagerClient.csproj:15` 的注释。

交付目录里放的五个文件在 `_pack-msi.ps1:82`（`installer\zxmc.wxs:45-52` 同五件）：主程序、三个原生库、`UpdateLog.MD`。

MSI 用 WiX 打，版本号要先换算成数字，见 `_pack-msi.ps1:23-32`。输出名在 `:56`。

便携包是 zip，文件名规则在 `_pack-common.ps1:141-155`。

桌面交付目录由 `_pack-zip.ps1:137-167` 的 `Copy-Fastout` 组装；AOT 是否生效看 `_pack-msi.ps1:142-145` 的体积判据，解出的 exe 小于 20 MB 判失败。

`IncludeSourceRevisionInInformationalVersion=false` 写在 `ZincXManagerClient.csproj:6`。版本串里不带提交哈希。

## 5.2 平台差异 {#s-5-2}

Windows 是主力平台。另外两套只保证能编出来。

| 平台 | 目标目录 | 差别 |
| --- | --- | --- |
| Windows | `publish\ZXMC-win-x64` | 有 MSI、便携 zip、亚克力 |
| Linux | `publish\ZXMC-linux-x64` | 只有 zip，权限位由 WSL 的 python3 写入；模糊看桌面环境 |
| macOS | `publish\ZXMC-macOS-arm64` | 打 `.app` 目录，关掉 AOT |

linux-x64 进 WSL 走 AOT，见 `_pack-zip.ps1:235-237`。arm64 与 macOS 跨体系编不了 AOT，退回单文件自包含，见 `:230-234`；AOT 失败可显式降级，见 `:249-255`。

macOS 产物是 `.app` 目录，可执行文件名由 `_pack-zip.ps1:92` 的 `CFBundleExecutable` 写死成 `ZincXManagerClient`。

模糊背景只有一部分平台给。判据在 `ZincXManagerClient\ThemeManager.cs:57`：

- Windows 与 macOS 直接当可用。
- Linux 只认 KDE 与 KWin，靠桌面环境变量判断。

拿不到模糊时不套亚克力，改用可读的纯色半透明。见 `ThemeManager.cs:49`。

三档模糊强度按平台取，见 `ThemeManager.cs:74`。Windows 有 `AcrylicBlur`，其它平台从 `Blur` 起。

## 5.3 版本号 {#s-5-3}

版本号写在 `ZincXManagerClient.csproj` 三处，三处含义不同。

| 元素 | 当前值 | 谁在用 |
| --- | --- | --- |
| `<Version>` | `0.5.0` | 程序集版本 |
| `<FileVersion>` | `0.5.0.0` | 文件属性里的版本 |
| `<InformationalVersion>` | `b0.5.0` | 界面显示、打包名、强制更新 |

三行在 `ZincXManagerClient.csproj:3` 到 `:5`。打包脚本以 ZXMS 的 `InformationalVersion` 为唯一来源，见 `_pack-common.ps1:93-124`。

MSI 的版本必须是纯数字：小版本 ×100 加字母序位（a=1），上限 255.255.65535，见 `_pack-msi.ps1:23-32`。

四端版本号必须一致：ZXMC、ZXMS、ZXMOS、ZXMM。这一条不是风格问题。

| 不一致的后果 | 现场表现 |
| --- | --- |
| 客户端比服务端旧 | 服务端回 `6034`，客户端断开 |
| 客户端比服务端新 | 新包旧端不认，功能静默失效 |
| 模组与客户端不同代 | 进服事件与踢人对不上号 |

所以版本号不许只改一端。改一处要同时改另外三处的 `<InformationalVersion>`。

`0.5.0` 与 `b0.5.0` 是两个东西。前者给程序集，后者给人看与给强制更新比。

正式发布前有两道核对：MSI 解包件数等于 5，见 `_pack-msi.ps1:126`；解出的 exe 不小于 20 MB，见 `:142-145`。体积掉下阈值说明 AOT 没生效。

本机配置见 [第 4 章](./04-local.md#s-4-1)。产物路径对不上先查 [第 6 章 6.2](./06-appendix.md#s-6-2)。

<!-- generated from tools/docgen/arch/zxmc/05-build.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
