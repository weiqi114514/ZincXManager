# 第 4 章 本机这一份

这一章说清客户端在本机写了哪些文件、老配置怎么补、日志放哪、单实例怎么绕过。

## 4.1 配置文件 {#s-4-1}

配置文件只有一个：`config.ini`，与主程序同目录。

路径在 `ZincXManagerClient\ClientConfig.cs:93`。取的是 `AppContext.BaseDirectory`，随程序走。

格式是一行一个键，键名小写，值后接 `&` 加中文名。`ClientConfig.cs:25` 起是键表。

| 分组 | 键 | 用途 |
| --- | --- | --- |
| 数据源 | `mode`、`czip`、`czport`、`ozip`、`ozport` | 连谁、连哪个端口 |
| 会话 | `user`、`userid`、`level`、`fullid` | 上次登录的账号 |
| 便捷登录 | `remember`、`savepassword`、`lasthash`、`lastlogin` | 记住账号与免登录 |
| 外观 | `theme`、`glass`、`alpha`、`wallpaper` | 配色、亚克力、透明度、壁纸 |
| 启动 | `oobe`、`oobestep`、`skipauth`、`startpage`、`startsection` | 首启引导与起始页 |
| 模块 | `modules` | 上次拿到的模块名单 |
| 更新 | `update.mode`、`update.mirror`、`updatecheck.version` | 更新方式与镜像 |
| 版本 | `configver` | 配置结构版本 |

其余键见 `ZincXManagerClient\ClientConfig.cs:25` 的 `Specs`：`mcserver`、`msgdays`、`msgcats`、`update.mirrors`、`update.relaunch`、`update.speed.*`。

取值约束写在中文名后面：整数写 `%1~65535`，0 与 1 写 `%0~1`，浮点加 `/f`。

缺键时 `Get` 自动写入缺省值，见 `ClientConfig.cs:105`。所以「没配过」与「配过」要看 `GetOrEmpty`。

`configver` 由迁移写，不要手改。写小了会重跑迁移，写大了会跳过后续迁移。

数据源那一组只在连接成功时回写。回写规则在 `ZincXManagerClient\ViewModels\ConnectViewModel.cs:444`。

## 4.2 配置迁移 {#s-4-2}

迁移在界面画出来之前跑一次，入口是 `ZincXManagerClient\Program.cs:41`。

代码在 `ZincXManagerClient\Services\ConfigMigrator.cs`。判断依据是 `configver` 这个键。

| 情况 | 行为 |
| --- | --- |
| 缺 `configver` | 当成版本 1 |
| 已等于当前版本 | 直接返回，不写盘 |
| 小于当前版本 | 先备份，再补齐 |

当前版本是 3，见 `ConfigMigrator.cs:25`。判断在 `:39`，跳过在 `:41`。

备份文件名为 `config.ini.bak-yyyyMMddHHmmss`，与配置同目录。备份按字节核对，核对不过就中止迁移，见 `:68`。

迁移做两件事：补齐缺键与中文名，补上镜像地址 `sixyin`。见 `:117`。

日志里会留一行「配置已从版本 X 迁移到 3」，见 `:60`。查不到这行说明没迁移。

迁移不删旧键。旧键留着不读，删掉反而无法对照旧版本现场。

## 4.3 日志 {#s-4-3}

日志是客户端唯一的线索，因为客户端没有控制台。

路径规则：程序目录下 `logs\ZXMCyyyy-MM-dd_HH-mm-ss.log`。见 `ZincXManagerShared\Logging\Logger.cs:110`。

| 优先级 | 来源 |
| --- | --- |
| 1 | 调用方显式传的目录 |
| 2 | `Logger.LogDirectory` |
| 3 | 环境变量 `ZXM_LOG_DIR` |
| 4 | 程序目录下 `logs` |

解析顺序在 `Logger.cs:84`。相对路径一律按程序目录算，见 `:102`。

等级六个：Debug、Trace、Info、Warning、Error、Fatal。文件里 `Warning` 写作 `Warn`。

等级表在 `ZincXManagerShared\Logging\LogLevel.cs`。低于设置等级的日志直接丢，见 `Logger.cs:131`。

日志不许写密码与令牌。两条具体规矩：

- 密码只传哈希，明文从不进日志。
- `510` 负载含令牌，出问题时只打段数，不打原文。见 `ZincXManagerClient\Chat\ChatBridge.cs:42`。

界面上的「日志」页读的是内存缓冲，不是文件。缓冲在 `ZincXManagerClient\Logging\LiveLog.cs`，启动时挂上，见 `Program.cs:69`。

`Program.cs:33` 把主线程命名为 `Main`。日志里才有 `[Program/Main]` 这样的标签。

## 4.4 单实例 {#s-4-4}

同一台机器只许开一个客户端。第二个实例直接退出。

互斥体名字是 `Local\ZincXManagerClient.SingleInstance`，见 `ZincXManagerClient\App.axaml.cs:25`。

第二个实例退出时留一行日志「已有一个客户端在运行,本次启动退出(单实例互斥)」，见 `:51`。

上一个实例被强杀时互斥体会被遗弃。代码把这种异常当成拿到互斥体，否则强杀一次就再也起不来。见 `:43`。

调试与测试要同时开多个客户端，设环境变量 `ZXM_NO_SINGLE_INSTANCE=1` 即可。判断在 `:33`。

| 场景 | 该不该绕过 |
| --- | --- |
| 正常使用 | 不绕过 |
| 同机对比两个账号 | 绕过 |
| 自动化测试 | 绕过 |

构建产物与版本号见 [第 5 章](./05-build.md#s-5-1)。连不上服务端先查 [第 6 章 6.2](./06-appendix.md#s-6-2)。

<!-- generated from tools/docgen/arch/zxmc/04-local.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
