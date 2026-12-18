# ZincXManager(锌X管理面板 · ZXM)

> [!WARNING]
> **开发状态:早期(Beta)** 大致能用   
> **不建议用在正式的生产服务器上** 数据结构等会变动

> [!TIP]
> **开发大量使用Vibe Coding。但也包含手写产物。Vibe非Wish，请注意区别。Wish才是许愿编程**   
> **作者在实际使用中暂未出现明显问题**   
> **作者可以自己手写修Bug**
>
> ZXMS是R2R自包含打包，其他都是AOT

面向 **Minecraft 服主与社区管理员** 的一体化管理面板:客户端连上服务端以后,既能管 MC 服务端,
也能做社区运营 —— 账号与权限、白名单、经济与商店、蓝图库、公告与消息推送等等。ZXMS/ZXMC/ZXMOS使用C#编写 ZXMM使用JAVA编写,采用分布式架构。

**官网**:<http://zxm.zincms.top>   
**官方服务端**:`IP：zincms.top 端口：25000`   
**官方服务端 (隧道)**:`IP：frp-cat.com 端口：48335`   
**交流群**:QQ `1129776132`   
**开源协议**:GPL-2.0   

---

## 下载与部署

| 你要装的东西 | 从哪拿 |
| --- | --- |
| 客户端 ZXMC | 官网[下载页](http://zxm.zincms.top/download.html):安装包(MSI,全机器安装)或免安装 ZIP |
| 子服务端 ZXMS(自建才需要) | 官网下载页 → 子服务端压缩包;部署步骤见官网[子服教程](http://zxm.zincms.top/arch/guide/server.html) |
| 官方服务端 ZXMOS | 由官方运行,**不需要你自建**;客户端默认连 `zincms.top:25000` |

## 从源码构建

前置:

| 依赖 | 要求 |
| --- | --- |
| .NET SDK 10 | 七个工程都是 `net10.0`,仓库没有 `global.json` |
| PowerShell 7 | 三个脚本都 `#Requires -Version 7.0`,用 `pwsh` 跑 |
| WiX 5 | 只给 MSI:`dotnet tool install --global wix --version 5.*`;PATH 上没有 `wix` 就报错(`_pack-msi.ps1:45-47`) |
| JDK 21 | 只给 ZXMM:`JDK21_HOME` / `JAVA_HOME` / `JAVA_HOME_21_X64` 任一指向 JDK 21 |
| Gradle | 只给 ZXMM:默认 PATH 上的 gradle → `GRADLE_HOME` → 工程自带 `gradlew.bat` |
| WSL | 默认发行版 Ubuntu,`ZXM_WSL_DISTRO` 可换;非 Windows 的 zip 与 linux-x64 的 AOT 在 WSL 里做(`_pack-common.ps1:217-225`) |
| 兄弟目录 `..\ZincXManager-Official` | ZXMOS 与 ZXMTL 的工程在这里,缺了这两个产品打不出来(`_pack-common.ps1:18`) |

入口:

| 文件 | 作用 |
| --- | --- |
| `_pack\打包全部.bat` | 依次跑 zip → msi → zxmm,任一步非 0 就停,最后打印 `ALL PACK OK` 或 `PACK FAILED`;额外参数原样转给 `_pack-zip.ps1`(`打包全部.bat:6-22`) |
| `_pack\_pack-zip.ps1` | 四个产品与 Tests 按 RID 出 zip,CHAT 只在 ZXMS 的 win-x64 里并进去,解包目录镜像到 Fastout |
| `_pack\_pack-msi.ps1` | ZXMC 的 win-x64 安装包(WiX 5),打完用 `msiexec /a` 解包自证 |
| `_pack\_pack-zxmm.ps1` | 用 Gradle 构建 ZXMM,出 jar,并在 Fastout 放可直投 mods 的副本 |
| `_pack\_pack-common.ps1` | 版本解析、路径、publish、zip、Fastout、SHA256;被上面三个点源载入,不单独运行(`_pack-common.ps1:3-4`) |

一条命令打完(zip → msi → zxmm,任一步失败即停):

```powershell
cd _pack
.\打包全部.bat
```

只打其中一部分(下面命令都在 `_pack` 目录里执行):

```powershell
pwsh -File .\_pack-zip.ps1 -Rid win-x64
pwsh -File .\_pack-msi.ps1
pwsh -File .\_pack-zxmm.ps1
```

开发态编译与运行(不产生交付包,出包一律走 `_pack` 脚本):

```powershell
dotnet build ZincXManager.slnx
dotnet run --project ZincXManagerClient
```

slnx 里只有 `ZincXManagerShared` / `ZincXManagerClient` / `ZincXManagerServer` / `tests\ZincXManagerLockProbe` 四个工程;`ZincXManagerChat` 与 `tests\ZincXManagerTests` 不在里面,要各自 `dotnet build` 或 `dotnet run`。

`_pack-zip.ps1` 常用参数(`_pack-zip.ps1:11-25`):

| 参数 | 作用 |
| --- | --- |
| `-Version` | 覆盖版本号,默认取 ZXMS 的 `InformationalVersion` |
| `-Rid` | 正式名 `-Rids`,可给多个;默认 `win-x64`、`win-arm64`、`linux-x64`、`linux-arm64`、`osx-x64`、`osx-arm64`,非法值直接报错 |
| `-Only ZXMS,ZXMC` | 只打指定产品(`ZXMOS` / `ZXMS` / `ZXMC` / `ZXMTL` / `Tests`) |
| `-SkipFastout` | 不写 Fastout |
| `-ReusePublish` | 复用 `.work\publish\<产品>-<RID>`,不重新 publish |
| `-AllowNoAotFallback` | AOT 失败时退回单文件自包含,结果标「降级」 |
| `-NoSign` | macOS 的 `.app` 不做 ad-hoc 签名 |
| `-AllowVersionDrift` | 七个工程版本不一致时只警告不报错 |
| `-WaitMinutes` | 等已有 dotnet 进程退出的上限,默认 10 分钟 |

`_pack-msi.ps1` 打 ZXMC 的 win-x64 安装包,常用参数(`_pack-msi.ps1:10-17`):

| 参数 | 作用 |
| --- | --- |
| `-Reuse` | 复用 `.work\publish\ZXMC-win-x64`,不重新 publish |
| `-Readme <路径>` | 把该文件作为「说明.txt」并入 MSI 说明页 |
| `-Version` / `-AllowVersionDrift` / `-OutRoot` / `-WorkRoot` | 与 zip 脚本同义;这个脚本没有 `-FastRoot` |

`_pack-zxmm.ps1` 用 Gradle 构建 ZXMM 并出 jar,常用参数(`_pack-zxmm.ps1:10-20`):

| 参数 | 作用 |
| --- | --- |
| `-ModRoot` | 模组工程目录,默认仓库内 `ZincXManagerMod` |
| `-Gradle` | 指定 gradle,默认 PATH 上的 gradle → `GRADLE_HOME` → 工程自带 `gradlew.bat` |
| `-JavaHome` | 指定 JDK 21,默认取 `JDK21_HOME` / `JAVA_HOME` / `JAVA_HOME_21_X64` |
| `-SkipBuild` | 复用已有 jar,不跑 Gradle |
| `-Version` / `-AllowVersionDrift` / `-OutRoot` / `-FastRoot` / `-WorkRoot` | 与 zip 脚本同义 |

目录与覆盖:

| 目录 | 内容与覆盖 |
| --- | --- |
| `_pack\out\<版本>\` | 只放打包产物(zip / msi / jar / `SHA256.txt`);换版本新建目录,旧版本保留(`_pack-zip.ps1:182-184`) |
| `_pack\Fastout\` | 按编号分目录 `1-官方服务端 ZXMOS` 到 `6-模组 ZXMM`;前四个产品下再按 `win` / `linux` / `macOS` 分平台,`5-全量测试` 只有 `win`,`6-模组` 下是 `mods` 与 `config`;全量跑(六个 RID 且 `-Only` 为空)时先把各产品目录整个清掉再重建,只存最新(`_pack-zip.ps1:192-200`) |
| `_pack\.work\` | publish 输出、artifacts、logs、tmp、stage,可随时删(`_pack-common.ps1:9`) |

三个根都能改:参数 `-OutRoot` / `-FastRoot` / `-WorkRoot` 优先,其次环境变量 `ZXM_PACK_OUT` / `ZXM_PACK_FAST` / `ZXM_PACK_WORK`,默认落在脚本旁(`_pack-common.ps1:20-22`、`:28-39`)。

产品、RID 与命名(`_pack-common.ps1:141-155`):

| 产品 | RID | 文件名 |
| --- | --- | --- |
| ZXMOS | 六个 RID 全出 | `ZincXManagerOServer-<版本>-<平台>-<架构>.zip` |
| ZXMS | 六个 RID 全出 | `ZincXManagerServer-<版本>-<平台>-<架构>.zip` |
| ZXMC | 六个 RID 全出;win-x64 的文件名带 `portable` | `ZincXManagerClient-<版本>-win-x64-portable.zip`、`ZincXManagerClient-<版本>-<平台>-<架构>.zip`(`portable` 是更新器唯一认的字样) |
| ZXMTL | 六个 RID 全出 | `ZincXManagerLicTool-<版本>-<平台>-<架构>.zip` |
| Tests | 只出 win-x64 | `ZincXManagerTests-<版本>-win-x64.zip` |
| ZXMM | 不分平台,单个 jar | `ZXMM-<版本>.jar`(`_pack-zxmm.ps1:58`) |
| ZXMC 安装包 | 只出 x64 | `ZincXManagerClient-<版本>-x64.msi`(`_pack-msi.ps1:56`) |

`-Rid osx-x64` / `osx-arm64` 的产物文件名里平台段写成 `macOS`(`_pack-common.ps1:127-134`)。

CHAT 只在 win-x64 编一次,单文件 exe 并进 ZXMS 包,不单独出 zip(`_pack-zip.ps1:50-54`、`:259-268`)。

AOT 规则:

- ZXMS 是 `PublishAot=false` + `PublishSingleFile=true`(R2R 自包含单文件),另生成 `lib\` 托管引用集给插件编译用(`_pack-zip.ps1:36-38`、`:279-284`);Tests 也是 false。
- ZXMOS / ZXMC / ZXMTL 默认 `PublishAot=true`(`_pack-zip.ps1:33-44`)。
- arm64 与 macOS 在 Windows 上编不了 AOT(没有 MSVC 交叉链接器、macOS 不能交叉 AOT),脚本退回「非 AOT 单文件自包含」(`_pack-zip.ps1:227-237`);linux-x64 的 AOT 进 WSL 里真编(`_pack-common.ps1:217-260`)。

客户端发布产物必须让 `ZincXManagerClient.exe` 与 `libSkiaSharp.dll`、`av_libglesv2.dll`、`libHarfBuzzSharp.dll` 同目录,少一个起不来;脚本打包时自动挑这几件。

版本与前置检查:

- 版本号唯一来源是 `ZincXManagerServer\ZincXManagerServer.csproj` 的 `<InformationalVersion>`(去掉 `+提交哈希`)。
- 七个工程版本必须一致,不一致直接抛错;`CHANGELOG.md` 里必须有 `## [<版本>]` 段,客户端 `UpdateLog.MD` 和 MSI 都读它,缺了打包会停(`_pack-common.ps1:93-124`、`:405-419`)。
- 打包前会等已有 dotnet 进程退出,最多 `-WaitMinutes` 分钟,超时报错(`_pack-common.ps1:65-77`)。
- 每次出包后在版本目录重写 `SHA256.txt`(`_pack-common.ps1:474-484`)。

当前 b0.5.0 的真实产物在 `_pack\out\b0.5.0\`:六个 RID 的 ZXMS / ZXMC / ZXMOS / ZXMTL zip、1 个 Tests zip、1 个 MSI、1 个 ZXMM jar 与 `SHA256.txt`。

## 项目结构

| 目录 | 说明 |
| --- | --- |
| `ZincXManagerClient` | 客户端 **ZXMC**:Avalonia 桌面界面(登录 / OOBE 向导 / 主界面 / 设置) |
| `ZincXManagerServer` | 子服务端 **ZXMS**:本服账号、封禁、消息、蓝图,负责与客户端和官方端通信 |
| `ZincXManagerOServerNO` | 官方服务端 **ZXMOS** 的 C++ 侧桩(只剩 `.vcxproj` 与几个 `.cpp`);真工程在兄弟目录 `..\ZincXManager-Official\ZincXManagerOServer` |
| `ZincXManagerMod` | 模组端 **ZXMM**:NeoForge 1.21.1 服务端模组,上报进服事件、执行 ZXMS 通过 21200 调用的方法 |
| `ZincXManagerChat` | 好友私聊宿主(BareChat) |
| `ZincXManagerLicTool` | 许可签发工具 **ZXMTL**;工程在兄弟目录 `..\ZincXManager-Official\ZincXManagerLicTool`,本目录只剩 `bin\` / `obj\` 残留 |
| `tests/` | 回归测试工程(套件口径见 `tests\ZincXManagerTests\Program.cs` 的 `TotalSuites`) |
| `docs-internal/` | 内部文档:模组说明、ZXMOS 设计稿、法律文本、`plugins\` 下五篇(AUTHOR / CONTRACT / MANIFEST / OPS / QUICKSTART)、`测试套件与回归.md`、`文档地图.md`、`arch-site-build-release.md` |
| `tools/docgen` | 架构文档源与生成脚本 |
| `ZXMWeb/` | 官网发布目录:根目录为手写 HTML 页面,`arch/` 为 VitePress 构建产物(源在 `tools\docgen\arch`,构建工程在 `tools\docgen\arch-src`) |
| `ZincXManagerShared` | 三端共用:协议、账号与权限、命令分发、日志、官方验证;插件契约(命名空间仍为 `ZincXManager.PluginApi`) |
| `ZincXManager.PluginApi.Generator` | 插件契约的代理生成器 |
| `installer/` | 客户端 MSI 定义 `zxmc.wxs`,由 `_pack\_pack-msi.ps1` 调用 |

## 四端架构与运行模式

- **客户端 ZXMC** —— 用户操作的桌面程序,一般跑在个人 PC 上
- **子服务端 ZXMS** —— 承担本服的数据与计算(账号、封禁、商店、蓝图、消息),一般和 MC 服务端在同一个网络里
- **官方服务端 ZXMOS** —— 官方社区与官方蓝图库,**仅由 ZXM 官方运行**
- **模组端 ZXMM** —— 与 ZXMS 通信,在 MC 服务端里执行踢人、控制台命令、改 server.properties、订阅控制台输出(`kick` / `console` / `config` / `console.tap`)。

通信全部走网络。ZXMC 有三种连接模式,`config.ini` 的 `mode` 就写这三个值:

- **OS**:只连子服务端
- **OOS**:只连官方服务端
- **SAOS**:同时连子服务端与官方服务端
  > 处于 SAOS 且已连上 ZXMS 时,ZXMC 经由 ZXMS 中转与 ZXMOS 通信;否则直连 ZXMOS。

ZXMS 有四种权限账号,从低到高:Player(玩家)/ LAdmin(低管)/ HAdmin(高管)/ System(系统,最高权限)。
ZXMOS 暂不透露

> TIPS:**官方服务端 ≠ 子服务端** —— 一个是官方提供、所有人共用的社区端,一个是各服自己部署的子端。

## 相关链接

- 官网:<http://zxm.zincms.top/>
- 更新日志: [官网日志页](http://zxm.zincms.top/changelog.html)
- 子服务端部署教程: <http://zxm.zincms.top/arch/guide/server.html>
- 交流群:QQ `1129776132`
- 有意加入开发:QQ `835964502`

## 许可证

[GPL-2.0](LICENSE)。ZXMC/ZXMM/ZXMS 是自由软件:你可以自由使用、修改与再分发,
但衍生作品必须同样以 GPL 授权,并保留版权声明。
