# 第 5 章 附录

这一章给两份速查：源码在哪、出事先看哪。

## 5.1 源码地图 {#s-5-1}

源码在 `ZincXManagerMod\src\main\java\com\zincxmanager\zxmm\`，六个文件。

表 5-1 六个 Java 文件

| 文件 | 管什么 | 关键位置 |
| --- | --- | --- |
| `ZxmmApi.java` | 监听、连接、行协议、12 个方法 | 分派 `:240-368`，主线程 `:917` |
| `ZxmmMod.java` | 模组入口与事件挂载 | 构造 `:42`，起监听 `:63` |
| `ZxmmConfig.java` | 读配置、写配置模板 | 读 `:55`，写 `:126` |
| `LoginCheckFeature.java` | 连接阶段问 ZXMS 要结论 | 判定 `:67-114` |
| `ConsoleBridge.java` | 执行控制台命令、订阅输出 | 执行 `:64`，订阅 `:115` |
| `ConfigFileWriter.java` | 改服务器目录下的配置文件 | 写 `:36`，防越界 `:120` |

其它文件：

- `build.gradle`：版本、依赖源、两个 run 配置。
- `neoforge.mods.toml`：模组元数据，`version` 必须纯数字。
- ZXMS 侧的对接在 `ZincXManagerServer\Zxms\ZxmmApi.cs`。

两份旧资料已滞后，别照抄：

- `docs-internal\ZXMM-技术文档.md` 仍写「进服事件先攒着」与 `check.failopen`、`check.grace`。
- `ZincXManagerMod\README-zxmm.md` 仍写 620/623 二进制协议与 `ZxmsLink.java`。

## 5.2 出错先查 {#s-5-2}

表 5-2 症状与查法

| 症状 | 先看哪 |
| --- | --- |
| 玩家进不去，提示账号验证服务不可用 | ZXMS 是否在跑、`api.port` 是否对得上（`LoginCheckFeature.java:71-83`） |
| 日志刷「拒绝未通过令牌校验的连接」 | 两边 `api.token` 是否一致（`ZxmmApi.java:185-188`） |
| 踢了人，人还在 | 回执是不是 err；玩家是否还在登录阶段（`ZxmmApi.java:410-416`） |
| 服务端启动崩在 mods.toml | `version` 是不是写成了 `bX.Y.Z`（`neoforge.mods.toml:9`） |
| 改了配置文件不生效 | 模组只在启动时读一次（`ZxmmConfig.java:98`） |
| ZXMS 改 server.properties 没效果 | 改完必须重启 MC |
| ZXMS 改配置报路径被拒 | 只能传服务器目录下的相对路径（`ConfigFileWriter.java:120`） |
| 控制台有输出，ZXMS 看不到 | 没订阅，先发 `console.tap` `1` |
| 日志里 `[ZXMM]` 行反复刷 | 自己的回执行被转发，见 `ConsoleBridge.java:213` |
| 事件没到 ZXMS | 断链时不上报、不攒队列（`ZxmmApi.java:101-104`） |
| `runServer` 里模组不工作 | 用 jar 验证：`gradlew build` 后放 `run\mods` |
| 启动日志说主线程 3 秒没做完 | 服务器卡顿，看 tick 耗时（`ZxmmApi.java:917-933`） |

<!-- generated from tools/docgen/arch/zxmm/05-appendix.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
