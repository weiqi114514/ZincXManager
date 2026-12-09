# 第 8 章 发布与产物

## 8.1 版本号必须四处一致 {#s-8-1}

一个版本号写在四个地方，必须同时改。

表 8-1 版本号位置

| 文件 | 字段 | 当前值 |
| --- | --- | --- |
| 各 `*.csproj` | `Version` | `0.5.0` |
| 各 `*.csproj` | `FileVersion` | `0.5.0.0` |
| 各 `*.csproj` | `InformationalVersion` | `b0.5.0` |
| `neoforge.mods.toml` | `version` | `0.5.0` |

模组的 `version` 只能写纯数字。

写成 `b0.5.0` 会让 FML 解析失败，服务端直接起不来。

这不是提示，是崩服。

客户端的 `InformationalVersion` 是给它自己看的。

启动横幅、202 包里的版本、更新比对都用它。

所以它是唯一带 `b` 前缀的地方。

## 8.2 打包脚本 {#s-8-2}

打包只走一个脚本：`_publish-aot.ps1`。

它一次出三类产物。

表 8-2 三类产物

| 类 | 平台 | 形态 |
| --- | --- | --- |
| Windows | 五个程序 | `ZXMOS`、`ZXMC`、`ZXMTL` 是 AOT 单文件，`ZXMS` 与 `Tests` 不是 |
| Linux | ZXMS、ZXMC | 在 WSL 里编，AOT 不能交叉编译 |
| macOS | ZXMC、ZXMS | 自包含单文件，客户端已套 `.app` |

脚本还出安装包：`.msi`、`.zip`、`.tar.gz` 与 `SHA256.txt`。

并行度默认 2，最多 3。

单文件 AOT 的目的是「双击就跑」，目标机器不用装 .NET 运行时。

`ZXMS` 与 `Tests` 例外，脚本对这两项传 `PublishAot=false`。

原因在插件系统：插件靠可回收的装配上下文（ALC，AssemblyLoadContext）加载。

ALC 只在 JIT 与 R2R 下工作，AOT 编出来的程序没有它。

所以 `ZXMS` 走 R2R，仍是单文件，只是不是 AOT 单文件。

`Tests` 跟着同一个理由：它要跑同一条插件编译管线与 ALC，还引用了 netstandard2.0 的生成器，AOT 会报 `NETSDK1207`。

`ZXMS` 的 csproj 里本来就写 `PublishAot=false`，但命令行会压过 csproj。

所以脚本必须按项目显式传，不能只靠 csproj。

## 8.3 产物长什么样 {#s-8-3}

单文件不等于只有一个文件。

下面按实际产物说。

表 8-3 产物内容

| 产物 | 主文件 | 还带什么 |
| --- | --- | --- |
| `ZXMS-win-x64` | `ZincXManagerServer.exe` 162 MB | `lib\`、`ZincXManagerChat.exe`、`ZincXManager.PluginApi.dll` |
| `ZXMC-win-x64` | `ZincXManagerClient.exe` 29 MB | 三个本地库：Skia、HarfBuzz、ANGLE |

两个值得注意的点。

第一，子服端目录里带着聊天宿主。

21300 的聊天后端是独立进程，随包一起发，由模块决定起不起。

第二，客户端必须带本地渲染库。

Avalonia 靠 Skia 画界面，缺库就是白窗口。

插件契约单独成一个 `dll`，因为插件要引用它编译。

## 8.4 站点发布 {#s-8-4}

站点没有打包脚本，走的是手工三步：构建、打包、上传。

第一步，重建文档站。

```powershell
# 在 tools\docgen\arch-src 下执行
cd tools\docgen\arch-src
npm run docs:build
```

默认输出到 `ZXMWeb\arch`，挂载路径是 `/arch/`。

改输出目录或挂载路径时用环境变量 `ZXM_SITE_ROOT` 与 `ARCH_BASE`。

第二步，打整站包。

`ZXMWeb\` 就是待上线的全部内容，直接按目录打包，不写固定脚本。

打包工具用 Python 的 `zipfile`，不用 `Compress-Archive`。

原因是包里可能带中文文件名，`Compress-Archive` 对中文名的处理不稳。

入口清单按 `os.walk` 走，压缩级别 9，同时算一份逐文件 sha256 清单。

第三步，上传与替换。

1. `scp` 上传 zip 到服务器。
2. 远端 `sha256sum` 与 `unzip -t` 校验。
3. 先 `tar` 备份旧站到 `/root/backup`。
4. 旧站整体改名让位，新站解压到临时目录再改名进来。
5. `chown -R www:www`，目录 755、文件 644。
6. `nginx -t` 通过后刷新。

`.user.ini` 不能进包。

它的 `open_basedir` 写死服务器路径，换机器会白屏。

替换时从旧站把它 `cp` 过去。

`tools\` 不进发布物。

文档生成器在 `tools` 下，`ZXMWeb\` 里没有它。

`docs-internal\`、`plugins\*.md`、`legal\`、`docs.zip` 也不进 `ZXMWeb\`。

判据是目录结构：`ZXMWeb\` 里只放能公开的东西，传错文件在打包前就不可能发生。

## 8.5 端口与网络约束 {#s-8-5}

五个端口各有归属。

表 8-4 端口

| 端口 | 谁监听 | 谁能连 |
| --- | --- | --- |
| 21000 | ZXMS | 客户端与模组 |
| 21200 | ZXMM 模组 | 只绑 127.0.0.1，子服端来连 |
| 21300 | ZXMChat | 本机与内网 |
| 25000 | ZXMOS | 客户端 |
| 25565 | MC 服务端 | 玩家 |

21200 只绑回环是硬要求。

绑到 `0.0.0.0` 又不填令牌，等于给公网留后门。

令牌要两边都填才校验，只填一边视为没配。

控制台踢人与查在线全走这条通道，它不开就等于没有这些能力。

## 8.6 启动期的自检依赖 {#s-8-6}

服务端启动前会检查几件事。

1. 端口能不能绑。
2. 日志文件能不能写。
3. 配置缺项要不要问。
4. 官方端要不要连。

第 1 项失败就直接退出，不带着半套状态跑。

客户端有一层单实例检查。

同机开第二个实例会被拦，环境变量 `ZXM_NO_SINGLE_INSTANCE=1` 可以绕过。

绕过只用于测试，正式使用不要开。