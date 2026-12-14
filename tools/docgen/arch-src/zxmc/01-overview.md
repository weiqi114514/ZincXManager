# 第 1 章 客户端做什么

这一章说清 ZXMC 的四个职责、启动三步、连的三个对端，以及越过边界的代价。

## 1.1 四个职责 {#s-1-1}

客户端只做四件事：显示、交互、调协议、存本机配置。业务判断全部在服务端。

| 职责 | 客户端做什么 | 代码位置 |
| --- | --- | --- |
| 显示 | 把服务端下发的数据画成导航、卡片、窗口 | `ZincXManagerClient\Modules\ModuleRegistry.cs` |
| 交互 | 收鼠标键盘，改界面状态 | `ZincXManagerClient\Views\` |
| 调协议 | 发请求、收回执，不改业务结论 | `ZincXManagerClient\ViewModels\ConnectViewModel.cs` |
| 存本机配置 | 写 `config.ini`、写日志、存本地消息 | `ZincXManagerClient\ClientConfig.cs` |

界面用的文字、图标、配色全在客户端。账号等级、模块开关、消息真假全在服务端。

打开 `ZincXManagerClient\Modules\ModuleRegistry.cs:20` 与 `:36` 能看到分区与卡片各只有一张表。改入口只改这一处。

## 1.2 启动三步 {#s-1-2}

三步顺序不能反。配置没补齐就画界面，界面会读到半套配置。

第一步，读配置。`Program.Main` 先开日志文件，再跑 `ConfigMigrator.Migrate()`。

第二步，连服务端。`App` 按 `oobe`、数据源、`skipauth` 三个键决定开哪个窗口。

第三步，收服务端下发的模块清单。登录成功后配置包 `2002` 带 `modules=` 行，客户端据此定入口。

依据：`ZincXManagerClient\Program.cs:36`（开日志）、`:41`（迁移）、`ZincXManagerClient\App.axaml.cs:79`（OOBE 分支）、`:89`（数据源判断）、`:115`（探测连接）、`ZincXManagerClient\Modules\ModuleState.cs:142`（解析名单）。

`App` 起主界面之前还做两件事：应用配色，把上次的账号填进会话（`ZincXManagerClient\App.axaml.cs:62` 与 `:65`）。

## 1.3 连哪三个对端 {#s-1-3}

客户端最多连三个对端。连谁由 `mode` 决定：`SAOS` 两者都连，`OS` 只连子服务端，`OOS` 只连官方端。

| 对端 | 地址来源 | 谁发起 | 干什么 |
| --- | --- | --- | --- |
| 子服务端 ZXMS 接入端口 | `czip` / `czport`，默认 21000 | 客户端 | 全部业务报文 |
| 官方端 ZXMOS | `ozip` / `ozport`，默认 `zincms.top:25000` | `OOS` 时客户端直连 | 账号、头像、官方社区 |
| 聊天宿主 HTTP | `510` 第一段端口，路径 `/chat` | 客户端 | 本服好友消息 |

`OS` 与 `SAOS` 下官方那一段由 ZXMS 自己连，客户端不碰。这条写在 `ZincXManagerClient\ViewModels\OobeViewModel.cs:193`。

聊天宿主的地址由 `ZincXManagerClient\Chat\ChatBridge.cs:47` 拼出：host 取客户端连的那个地址，端口取 `510` 第一段。

官方端默认地址写死在客户端一处：`ZincXManagerClient\OfficialServer.cs:16`（域名）与 `:19`（端口）。

## 1.4 越界代价 {#s-1-4}

两条红线：不许读写服务端文件，不许有业务规则。

读写服务端文件的代价是权限失效。客户端能改的只有本机 `config.ini` 与日志。

写业务规则的代价是两端判据分叉。同一件事两处判断，升级时漏改一处就出事故。

客户端该做与不该做：

| 场景 | 客户端做 | 服务端做 |
| --- | --- | --- |
| 模块开关 | 按名单藏入口 | 定名单，关掉包 |
| 登录 | 发账号哈希，弹确认窗 | 判密码、判等级、判同机 |
| 好友消息 | 上屏、补序号、标状态 | 存消息、转发、补发 |
| 强制更新 | 显示提示并断开 | 比版本号、回 `6034` |

协议号只有一份真源：`ZincXManagerShared\Network\Protocol.cs`。业务代码引用常量名，不写数字。

连上之后先做什么，见 [第 3 章 3.1](./03-protocol.md#s-3-1)。界面怎么排，见 [第 2 章 2.1](./02-ui.md#s-2-1)。

<!-- generated from tools/docgen/arch/zxmc/01-overview.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
