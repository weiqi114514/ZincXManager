# 第 4 章 配置、写 server.properties、构建

这一章给三个操作口径：改模组配置、让 ZXMS 改服务器配置、把模组编出来。

## 4.1 配置文件与键 {#s-4-1}

配置在 `config/zxmm.properties`，UTF-8，由模组自己写（`ZxmmConfig.java:21`、`:126`）。

表 4-1 配置键

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `server.id` | 首次生成 | 本服编号，9 位正整数 |
| `server.name` | 空 | 本服名称，空则由 ZXMS 用编号显示 |
| `api.host` | `127.0.0.1` | 监听地址，别改 `0.0.0.0` |
| `api.port` | `21200` | 监听端口 |
| `api.token` | 空 | 共享令牌。填了就必须收到 `hello|令牌`，5 秒没有即断连；空则不校验 |
| `check.enabled` | `true` | 总开关，`false` 则不上报进服 |
| `check.offline` | `1` | ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由：`0` 放行，`1` 拒绝 |
| `console.mode` | `0` | 控制台走哪条路，模组只读不用 |

`check.offline` 只在 ZXMS 没连上，或连上后 3 秒内没收到 `joinok` 或拒绝理由时生效；收到拒绝理由直接断开，不读 `check.offline`（`LoginCheckFeature.java:96-100`）。解析为整数 `0` 才放行；缺项、非数字、其它值按 `1` 处理（`ZxmmConfig.java:73-74`）。

`console.mode` 的注释说上报给 ZXMS 对齐。实际没有上报，身份行里没有这个字段（`ZxmmApi.java:213`）。

已删的旧键有五个：`zxms.host`、`zxms.port`、`check.remember`、`check.failopen`、`check.grace`（`ZxmmConfig.java:24-25`）。

读到旧键就重写一份带注释的规范文件，你改过的有效值保留（`ZxmmConfig.java:88-91`）。

改完重启服务器生效。模组不会热读配置文件（`ZxmmConfig.java:98`）。

读文件失败就用默认值，不拦启动（`ZxmmConfig.java:63-66`）。

编号缺失或被改成非正数，会重新生成一个 9 位正整数（`ZxmmConfig.java:81-85`）。

## 4.2 写 server.properties {#s-4-2}

ZXMS 通过 `config` 方法让模组改文件（`ZxmmApi.java:300-312`）。

这条路径只能写。方法表里没有读文件的方法（见 [2.4](./02-channel.md#s-2-4)）。

返回值是改之前的值，用于回显（`ConfigFileWriter.java:36`）。

路径只接受服务器目录下的相对路径（`ConfigFileWriter.java:120-160`）。

表 4-2 会被拒的路径

| 写法 | 结果 | 位置 |
| --- | --- | --- |
| 绝对路径 | err `只接受服务器目录下的相对路径` | `:133-134` |
| 带盘符 | err `只接受服务器目录下的相对路径` | `:133-134` |
| 含 `..` | err `路径里不允许出现 ..` | `:137-139` |
| 跑出服务器目录 | err `路径跑出服务器目录了` | `:151-152` |
| 符号链接逃逸 | err `路径经链接跑出服务器目录了` | `:156-160` |
| 键名为空 | err `键名不能为空` | `:40-41` |
| 文件路径为空 | err `文件路径是空的` | `:126-127` |

路径类的拒收文案末尾都带 `: 原始值`，原值照抄回去便于排查（`:134`、`:139`、`:148`、`:152`、`:159`）。

键已存在就改那一行，不存在就追加到文件末尾（`ConfigFileWriter.java:36-118`）。

原文件的换行风格保留：CRLF 仍是 CRLF。

写入走临时文件加原子改名，不留半截文件（`ConfigFileWriter.java:267`）。

`server.properties` 只在启动时读一次。所以改完要重启 MC 才生效。

## 4.3 构建与部署 {#s-4-3}

表 4-3 构建参数

| 项 | 值 | 位置 |
| --- | --- | --- |
| JDK | 21 | `build.gradle:7` |
| NeoForge | 21.1.264 | `build.gradle:11` |
| moddev 插件 | 2.0.78 | `build.gradle:3` |
| 用户可见版本 | `b0.6.0` | `build.gradle:34` |
| 机器版 | `0.6.0` | `neoforge.mods.toml:9` |

Maven 有四个源：两个国内 bmclapi 镜像、Mojang 库站、Maven Central（`build.gradle:28-31`）。插件仓单独配在 `settings.gradle:1-6`，含 `gradlePluginPortal()`。

`maven.neoforged.net` 上没有镜像的两个包要代理才拉得到（`build.gradle:25-26`）。

`mods.toml` 的 `version` 必须纯数字。写 `b0.6.0` 会让 FML 解析失败，服务端直接崩（`neoforge.mods.toml:8-9`）。

用户看到的版本由 `displayName` 与启动日志给（`neoforge.mods.toml:10`）。

部署两步：

1. 执行 `gradlew build`。
2. 把 `build\libs\ZXMM-b0.6.0.jar` 放进服务端的 `mods\`。

`gradlew runServer` 用 `classes` 目录当模组（`build.gradle:12-15`）。

要验证真实行为必须走 jar：build 出来放 `run\mods\`，再跑 `runServer`。

客户端不用装。依赖里的 `side` 写的是 `SERVER`（`neoforge.mods.toml:22`、`:29`）。

<!-- generated from tools/docgen/arch/zxmm/04-config.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
