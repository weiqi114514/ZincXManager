# 第 6 章 附录

这一章给两张速查表：目录对应哪些类，出问题先看哪里。

## 6.1 源码地图 {#s-6-1}

客户端代码全在 `ZincXManagerClient\`。共享的协议、日志、模块名在 `ZincXManagerShared\`。

| 目录或文件 | 关键类 | 管什么 |
| --- | --- | --- |
| `Program.cs` | `Program` | 进程入口，开日志、跑配置迁移 |
| `App.axaml.cs` | `App` | 单实例、选首个窗口、应用配色 |
| `ViewModels\` | `MainViewModel`、`ConnectViewModel`、`LoginViewModel` | 界面状态、连接、登录 |
| `ViewModels\` | `SettingsViewModel`、`OobeViewModel`、`TerminalViewModel` | 设置、首启引导、控制台 |
| `Views\` | `MainWindow`、`ChatWindow`、`FriendsWindow` | 主窗、聊天、好友 |
| `Views\` | `LoginRequestWindow`、`OobeWindow`、`StartupWindow` | 进服确认、首启、启动探测 |
| `Modules\` | `ModuleRegistry`、`ModuleState` | 分区与卡片、模块开关 |
| `Modules\` | `Sections`、`Cards*` | 分区定义、卡片定义 |
| `Chat\` | `ChatBridge`、`ChatApi` | 聊天门牌、聊天 HTTP |
| `Services\` | `ConfigMigrator`、`UpdateService`、`MirrorSpeedConfig` | 配置迁移、更新、镜像测速 |
| `Models\` | `MessageItem`、`AccountLevels`、`NavItem` | 消息、账号等级、导航项 |
| 根目录 | `ClientConfig`、`ClientSession` | 配置读写、当前会话 |
| 根目录 | `ThemeManager`、`MessageStore`、`OfficialServer` | 主题、本地消息、官方地址 |

共享库里客户端直接用的四份：

| 文件 | 用途 |
| --- | --- |
| `ZincXManagerShared\Network\Protocol.cs` | 协议号唯一真源 |
| `ZincXManagerShared\Chat\ChatHello.cs` | 从 `510` 认出自己是谁 |
| `ZincXManagerShared\Modules\ModuleCatalog.cs` | 模块编号与中文名 |
| `ZincXManagerShared\Logging\Logger.cs` | 日志文件 |

`Protocol.cs` 的号段与旧文档对不上。旧文档写的 `400` 与 `401` 现在是 `3080` 与 `3081`。

登录确认与绑定那批旧号是 `620` 到 `630`，现在 `6020`–`6031` 共 12 个号全在册。以 `Protocol.cs` 为准。

行号以 master 当前提交为基准。改动后行号会漂，先按类名与方法名定位。

## 6.2 出错先查 {#s-6-2}

先看日志。客户端的日志在程序目录 `logs\` 下，按时间排序取最新一个。

| 症状 | 先看哪里 |
| --- | --- |
| 双击没反应 | 日志有无「已有一个客户端在运行」，见 `App.axaml.cs:51` |
| 连上但一直停在启动窗 | `2000` 身份包有没有到，模式是否匹配，见 `ConnectViewModel.cs:462`（文案 `:476`） |
| 登录四秒后报没回应 | 数据源地址与端口，服务端有没有回 `6001` |
| 聊天每句都 404 | 本服编号取错，见 `ChatHello.cs:25` |
| 某个入口不显示 | 服务端 `modules=` 名单，见 `ModuleState.cs:142` |
| 老配置少新键 | `configver` 值与 `config.ini.bak-*`，见 `ConfigMigrator.cs:39` |
| 加密协商失败 | 服务端没回 `3081`，看是不是旧版 ZXMS |
| 掉线后不自动重连 | 日志「自动重连失败」，满 5 次已切回连接页 |
| 界面提示需要更新 | 服务端回 `6034`，客户端版本低于门槛 |
| 头像不显示 | `6004` 有没有回，`6005` 是否为空字节 |
| 窗口关不掉 | 模块被关时窗口会自动收，见 `MainWindow.axaml.cs:1484` |
| 包被丢弃 | 所属模块已关，见 `MainWindow.axaml.cs:906` |

诊断三步，按顺序做：

1. 看日志里最后一次连接与登录的结论行。
2. 用 `mode` 与对端自报类型对一遍。
3. 核对 `Protocol.cs` 常量与对端版本。

前两步能定位九成连接问题。第三步能定位「接口都在但没反应」这一类。

协议往返细节见 [第 3 章](./03-protocol.md#s-3-1)。模组那一段见 [ZXMM 通道](../zxmm/02-channel.md)。插件见 [插件参考](../plugins/index.md)。

<!-- generated from tools/docgen/arch/zxmc/06-appendix.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
