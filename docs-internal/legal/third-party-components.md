# ZincXManager 第三方组件清单（SBOM）

- 清单版本：1.0
- 生效日期：2026 年 11 月 18 日
- 数据来源：各项目 `obj/project.assets.json` 的实际还原结果，许可证取自 NuGet 包内 `.nuspec` 的 `license` 字段或包内 `LICENSE` 文件正文

> 清单版本号独立于软件版本号。只有依赖包、版本或许可证发生变化时，才更新上面这两行。

本清单对应《用户服务协议》8.2 条。本软件自身以 GPL-2.0 发布（见仓库根 `LICENSE`），本清单只列**第三方**组件。

## 一、结论

| 项目 | 数量 |
| --- | --- |
| 全部第三方包（合并去重后） | 61 |
| MIT 许可证 | 55 |
| Apache-2.0 许可证 | 3 |
| BSD 风格许可证（ANGLE） | 1 |
| 包元数据未标注许可证 | 2（见第四节，已在源码层面核对） |
| **GPL / AGPL / LGPL 等强传染性许可证** | **0** |

**本软件没有引入任何要求衍生作品一并开源的强传染性许可证组件。** 本软件自身的 GPL-2.0 是我们自己的选择，与第三方组件无关。

数法：取 7 个有 `obj/project.assets.json` 的工程（客户端 / 服务端 / 插件API / 插件API生成器 / 共享层 / 聊天 / 测试）的还原结果，合并去重、只计 `libraries` 里 `type -eq 'package'` 的条目；`ZincXManagerLicTool` 没有 assets 文件，未计入；测试辅助工程 `tests\ZincXManagerLockProbe` 未引入额外包。

## 二、按许可证分组

### 2.1 MIT（55 个）

| 包名 | 版本 | 使用项目 |
| --- | --- | --- |
| Avalonia | 12.1.2 | 客户端 |
| Avalonia.BuildServices | 11.3.2 | 客户端 |
| Avalonia.Desktop | 12.1.2 | 客户端 |
| Avalonia.Fonts.Inter | 12.1.2 | 客户端 |
| Avalonia.FreeDesktop | 12.1.2 | 客户端 |
| Avalonia.FreeDesktop.AtSpi | 12.1.2 | 客户端 |
| Avalonia.HarfBuzz | 12.1.2 | 客户端 |
| Avalonia.Native | 12.1.2 | 客户端 |
| Avalonia.Remote.Protocol | 12.1.2 | 客户端 |
| Avalonia.Skia | 12.1.2 | 客户端 |
| Avalonia.Themes.Fluent | 12.1.2 | 客户端 |
| Avalonia.Win32 | 12.1.2 | 客户端 |
| Avalonia.X11 | 12.1.2 | 客户端 |
| BareChat | 0.2.0 | 聊天 |
| BareChat.Core | 0.2.0 | 聊天 |
| BouncyCastle.Cryptography | 2.7.0 | 客户端、服务端、共享层、聊天、测试 |
| CommunityToolkit.Mvvm | 8.4.2 | 客户端 |
| HarfBuzzSharp | 8.3.1.3 | 客户端 |
| HarfBuzzSharp.NativeAssets.Linux | 8.3.1.3 | 客户端 |
| HarfBuzzSharp.NativeAssets.macOS | 8.3.1.3 | 客户端 |
| HarfBuzzSharp.NativeAssets.WebAssembly | 8.3.1.3 | 客户端 |
| HarfBuzzSharp.NativeAssets.Win32 | 8.3.1.3 | 客户端 |
| Lib.Net.Http.EncryptedContentEncoding | 2.1.1 | 聊天 |
| Lib.Net.Http.WebPush | 3.3.1 | 聊天 |
| MicroCom.Runtime | 0.11.6 | 客户端 |
| Microsoft.CodeAnalysis.Analyzers | 5.9.0 | 服务端、插件API生成器、测试 |
| Microsoft.CodeAnalysis.Common | 5.12.0 | 服务端、插件API生成器、测试 |
| Microsoft.CodeAnalysis.CSharp | 5.12.0 | 服务端、插件API生成器、测试 |
| Microsoft.Data.Sqlite | 10.0.9 | 聊天 |
| Microsoft.Data.Sqlite.Core | 10.0.9 | 聊天 |
| Microsoft.DotNet.ILCompiler | 10.0.15 | 客户端 |
| Microsoft.Extensions.DependencyInjection.Abstractions | 8.0.0 | 客户端 |
| Microsoft.Extensions.Logging.Abstractions | 8.0.0 | 客户端 |
| Microsoft.IO.RecyclableMemoryStream | 3.0.1 | 客户端 |
| Microsoft.NETCore.Platforms | 1.1.0 | 插件API生成器 |
| Microsoft.NET.ILLink.Tasks | 10.0.15 | 共享层、客户端、插件API |
| runtime.win-x64.Microsoft.DotNet.ILCompiler | 10.0.15 | 客户端 |
| NETStandard.Library | 2.0.3 | 插件API生成器 |
| SkiaSharp | 3.119.4 | 客户端 |
| SkiaSharp.NativeAssets.Linux | 3.119.4 | 客户端 |
| SkiaSharp.NativeAssets.macOS | 3.119.4 | 客户端 |
| SkiaSharp.NativeAssets.WebAssembly | 3.119.4 | 客户端 |
| SkiaSharp.NativeAssets.Win32 | 3.119.4 | 客户端 |
| Standard.Licensing | 1.3.1 | 客户端、服务端、共享层、聊天、测试 |
| System.Buffers | 4.6.1 | 插件API生成器 |
| System.Collections.Immutable | 10.0.10 | 插件API生成器 |
| System.Diagnostics.EventLog | 10.0.0 | 测试 |
| System.Memory | 4.6.3 | 插件API生成器 |
| System.Numerics.Vectors | 4.6.1 | 插件API生成器 |
| System.Reflection.Metadata | 10.0.10 | 插件API生成器 |
| System.Runtime.CompilerServices.Unsafe | 6.1.2 | 插件API生成器 |
| System.ServiceProcess.ServiceController | 10.0.0 | 测试 |
| System.Text.Encoding.CodePages | 8.0.0 / 10.0.0 | 插件API生成器 / 测试 |
| System.Threading.Tasks.Extensions | 4.6.3 | 插件API生成器 |
| Tmds.DBus.Protocol | 0.94.1 | 客户端 |

其中 `Microsoft.NETCore.Platforms` 1.1.0 与 `NETStandard.Library` 2.0.3 的 `.nuspec` 没有 `license` 字段，只有 `licenseUrl`（`fwlink/?LinkId=329770` 与 dotnet/standard 的 `LICENSE.TXT`），正文均为 MIT，故计入本节；其余 10 个新补的包 `license` 字段直接写 `MIT`。

### 2.2 Apache-2.0（3 个）

| 包名 | 版本 | 使用项目 | 说明 |
| --- | --- | --- | --- |
| SQLitePCLRaw.bundle_e_sqlite3 | 2.1.11 | 聊天 | SQLite 的 .NET 绑定，Apache-2.0 |
| SQLitePCLRaw.core | 2.1.11 | 聊天 | 同上 |
| SQLitePCLRaw.provider.e_sqlite3 | 2.1.11 | 聊天 | 同上 |

Apache-2.0 允许在 GPL-2.0 项目中使用，两者兼容。

### 2.3 BSD 风格（1 个）

| 包名 | 版本 | 使用项目 | 说明 |
| --- | --- | --- | --- |
| Avalonia.Angle.Windows.Natives | 2.1.27548.20260419 | 客户端 | ANGLE 项目（OpenGL ES 到 Direct3D 的转换层），包内 `LICENSE` 是标准 BSD 三条款正文 |

## 三、原生组件

下列包内含不同平台的原生二进制，不含托管代码：

- `SkiaSharp.NativeAssets.*`、`HarfBuzzSharp.NativeAssets.*`：图形与文字渲染的原生库，随 Avalonia 一起分发
- `SQLitePCLRaw.lib.e_sqlite3`：SQLite 原生库，仅聊天模块使用
- `runtime.win-x64.Microsoft.DotNet.ILCompiler`：AOT 编译用的 ILCompiler 运行时，只参与构建

SQLite 本身已进入公共领域（public domain），不受版权限制。

## 四、两个包未在元数据里标注许可证

下面两个包的 `.nuspec` 既没有 `license` 字段、也没有 `licenseUrl`，我们按包内容与上游项目做了核对（另有 2 个只有 `licenseUrl`，正文是 MIT，已计入 2.1 末段）：

| 包名 | 版本 | 核对结论 |
| --- | --- | --- |
| AvaloniaUI.DiagnosticsSupport | 2.2.3 | 作者是 AvaloniaUI OÜ，与 Avalonia 同一发布方，Avalonia 全系为 MIT。此包只提供调试器连接桥，不参与正常运行逻辑 |
| SQLitePCLRaw.lib.e_sqlite3 | 3.50.3 | 包内 `README.md` 写明「This library is open source (Apache License v2)」，内容是 SQLite 原生库的构建产物 |

如果你对此有疑问，可以直接查看包内文件或上游仓库核对。

## 五、怎么自己复核

本清单可以从源码重新生成，不需要信任本文：

```powershell
# 列出某个项目还原出的全部包
$j = Get-Content ZincXManagerClient\obj\project.assets.json -Raw | ConvertFrom-Json
$j.libraries.PSObject.Properties |
  Where-Object { $_.Value.type -eq 'package' } |
  ForEach-Object { $_.Name }
```

查某个包的许可证：

```powershell
# nuspec 里的 license 字段
Get-ChildItem "$env:USERPROFILE\.nuget\packages\avalonia\12.1.2" -Filter *.nuspec |
  Get-Content -Raw
```

或者直接看 NuGet 缓存目录里对应版本的 `LICENSE` 文件。

## 六、这个清单什么时候要更新

- 新增或升级任何 NuGet 包
- 引入新的原生依赖
- 发布新版本

清单与代码不一致时，以 `project.assets.json` 的实际还原结果为准。
