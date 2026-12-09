# 第 4 章 五个程序

## 4.1 谁在跑，谁连谁 {#s-4-1}

五个程序各是一个进程，靠 TCP 互相连。

下面这张表先说清入口与端口，后面几节逐个小节展开。

表 4-1 五个程序的入口与端口

| 程序 | 源码目录 | 入口 | 形态 | 监听 |
| --- | --- | --- | --- | --- |
| ZXMC 客户端 | `ZincXManagerClient` | `Program.cs` 的 `Main` | 桌面窗口（Avalonia） | 不监听 |
| ZXMS 子服务端 | `ZincXManagerServer` | `Program.cs` 的 `Main` | 控制台 | 21000（`czport` 可改） |
| ZXMChat 聊天宿主 | `ZincXManagerChat` | `Program.cs` 的 `Main` | 控制台（ASP.NET Core） | 21300 |
| ZXMOS 官方端 | `ZincXManagerOServer` | `Program.cs` 的 `Main` | 控制台 | 25000 |
| ZXMTL 许可证工具 | `ZincXManagerLicTool` | `Program.cs` 的 `Main` | 一次性命令 | 不监听 |

官方端与许可证工具在另一个仓库。

它们不在主仓 `E:\report\ZincXManager` 里，在同级的 `ZincXManager-Official` 下。

连接方向只有一种：客户端与子服端都主动去连，服务端从不反连客户端。

例外是模组的 21200 通道，那里子服端是连接方，见第 3.7 节。

## 4.2 ZXMC 客户端 {#s-4-2}

客户端是唯一有界面的程序。

它的主干只有三步，顺序不能换。

1. 打开日志文件，失败也继续跑。
2. 把老版本配置迁移到当前格式。
3. 起 Avalonia 桌面应用，阻塞到主窗口关闭。

第 2 步必须早于界面。

界面各处会读镜像清单和测速参数，配置只迁移一半就会读到空值。

源码：`ZincXManagerClient\Program.cs:31` 的 `[STAThread] public static void Main`。

```csharp
var logReady = OpenLog();          // 失败不阻止启动，之后只是不落盘
try
{
    ConfigMigrator.Migrate();      // 界面起来之前补齐老配置
    RunDesktop(args);              // 阻塞到主窗口关闭
}
catch (Exception ex)
{
    Logger.Log(LogLevel.Error, "[ZXMC] 启动失败:" + ex);
    throw;
}
finally
{
    Logger.Log(LogLevel.Info, "[ZXMC] 客户端退出");
}
```

客户端自己不判断业务。

该不该显示某个功能，由服务端在 202 包里下发的模块清单决定。

界面层分三块：视图（`Views`）、视图模型（`ViewModels`）、模块卡片（`Modules`）。

模块卡片是导航入口，第 5 章细说。

客户端连三个对端：子服端、官方端、聊天后端。

地址与端口全部来自 `config.ini` 的键 `czip` / `czport` 与官方端键。

## 4.3 ZXMS 子服务端 {#s-4-3}

子服端是业务决策的唯一位置。

它的 `Main` 有十二步，顺序本身就是约束。

下面按执行顺序列出，并说明哪几步调换会出事。

表 4-2 ZXMS 启动顺序

| 步 | 做什么 | 为什么是这个位置 |
| --- | --- | --- |
| 1 | 记启动时刻、给主线程起名 | 日志标签要是 `[Program/Main]` |
| 2 | 打版本横幅、开日志 | 后面任何一步出错都能落盘 |
| 3 | 读 `config.ini` | 名称、服编号、端口、是否连官方都在里面 |
| 4 | 建命令表 `CommandHandler` | 模块的命令是装配时注册上去的 |
| 5 | `WarnLegacyPluginModules` | 必须在装配前，否则旧键被清洗掉读不到 |
| 6 | `ModuleRegistry.Load` | 开着的实例化并接管包，关着的一个字节不加载 |
| 7 | `PluginDataStore.EnsureRoot` + `PluginRegistry.Start` | 模块关着就不扫插件目录 |
| 8 | `PluginRegistry.RegisterCommands` | 插件命令挂到同一张命令表 |
| 9 | `_zxmmApi.Start` | 放在装配后，进服事件才知道写哪个分区 |
| 10 | `ConnectAllZxmm` | 登记表里其它子服也一并建连 |
| 11 | `new TcpServer(IPAddress.Any, czport)` | 装配完成再开门 |
| 12 | 挂 `Connected` / `Disconnected` 处理 | 开门前必须先有处理函数 |

第 4 步和第 6 步的先后是硬约束。

命令表先有，模块装配时才把它自己的命令注册进去；反过来，模块就注册不到命令。

第 7 步用的是 `IsDisabled` 与 `IsHalf`，不是 `IsOn`。

插件系统没有自己的模块实例，`IsOn` 查的是已装配的模块表，永远查不到它。

第 9 步放在第 6 步之后也是硬约束。

数据分离模块在装配时定好分区表，进服事件第一笔才不会写错目录。

### 4.3.1 接入时的三个包 {#s-4-3-1}

连接一进来，子服端主动发三个包。

1. 2000 `SOnline`：内容固定为 `ZXMS`，对端据此认出这是子服端。
2. 2001 `ServerName`：本服对外名称，每次接入现读配置。
3. 202 `ServerConfig`：消息保留天数、广场名、本次关掉的模块清单。

第 3 个包是模块开关的唯一来源。

客户端拿到清单后隐藏入口，已经打开的窗口自己关掉。

名称用 `name` 命令改完，新接入的连接立刻拿到新名称，老连接不受影响。

### 4.3.2 断开时收尾 {#s-4-3-2}

断开处理只做清理，不碰业务表。

要清的东西按顺序是：限速桶、限速告警时间、该连接绑定的服、控制台输出订阅。

少清一样，字典就只增不减。

### 4.3.3 内存里的几本表 {#s-4-3-3}

子服端用静态字段放全局状态。

它们都是「一次进程内有效」的：进程重启即清空。

表 4-3 子服端常驻表

| 字段 | 键 | 值 | 用途 |
| --- | --- | --- | --- |
| `PendingLogins` | 请求编号 | 待确认登录 | 登录确认弹窗未回答 |
| `PendingBinds` | 确认令牌 | 待确认绑定 | 用户点 631 才写绑定表 |
| `BindCodes` | 绑定码 | 玩家名与生成时间 | 玩家在游戏里输的码 |
| `LoginArray` | 玩家名 | 到期时间 | 确认通过后 5 分钟内直接放行 |
| `MegBackWaits` | 包编号 | 等待句柄 | `-os` 查历史用 |

`LoginArray` 有过一次事故。

解绑或改绑后没清这张表，旧玩家仍能免确认进服。

现在解绑与改绑都在同一步清掉表与 `PersistentLogin.txt`。

## 4.4 ZXMChat 聊天宿主 {#s-4-4}

聊天宿主只管消息存取，不懂业务。

它把消息按房间落盘，对客户端只暴露 `/chat` 前缀下的 HTTP 接口。

三个启动参数：

1. `--port`，默认 21300。
2. `--data`，默认 `Data/chat`。
3. `--secret`，签名密钥，长度不小于 16。

密钥优先从环境变量读。

理由写在注释里：命令行参数在进程列表里人人可见，等于把密钥挂在外面。

```csharp
var secret = Environment.GetEnvironmentVariable(ArgSecretEnv) ?? "";
if (secret.Length < 16) secret = ReadStringArg(args, ArgSecret, "");
if (secret.Length < 16) return ExitBadArgs;   // 缺密钥直接退出，不降级
```

启动参数也不喂给配置源。

代码里显式写 `Args = []`，避免密钥进配置树，任何能 dump 配置的地方都看得到。

宿主由模块拉起，不是由 `Main` 直接起。

聊天模块关掉，21300 就不监听。

## 4.5 ZXMOS 官方端 {#s-4-5}

官方端只做三件事：账号、头像、消息转运。

它不懂子服的功能开关，也不碰 MC 世界。

默认端口 25000，客户端里也是这个默认值。

程序按功能拆成 `partial class Program` 加几个独立类型。

表 4-4 官方端主要文件

| 文件 | 大小 | 管什么 |
| --- | --- | --- |
| `Program.cs` | 91,336 | 主循环、包分派、账号与在线表 |
| `Blacklist.cs` | 8,896 | 封禁名单 |
| `CrossRelay.cs` | 10,927 | 跨服消息转运 |
| `CrossServer.cs` | 4,046 | 跨服连接登记 |
| `MessageArchive.cs` | 7,317 | 消息归档 |
| `Command\ZxmosCommands.cs` | 29,316 | 25 条命令，另有 `config` 在 `Program.cs` |

大小取仓库里的版本，行尾是 LF。

磁盘上的同一份带 CRLF，每行多一个字节。

`ZxmosCommands.cs` 磁盘上是 30,030 B（714 行），恰好比仓库版本多 714 个字节。

表里取仓库值，不取磁盘值：未提交改动也会让磁盘字节变。

`ZxmosCommands.cs` 自己登记 25 条，`config` 那条登记在 `ZincXManagerOServer\Program.cs:1376`，两处合计 26 条。

连接登记表 API 是 `Registry.Find`、`SetRole`、`SetAccount`、`All`。

角色字符串只有两个值：`ZXMS` 与 `ZXMC`。

## 4.6 ZXMTL 许可证工具 {#s-4-6}

这是一次性命令工具，跑完就退出。

它只有三个子命令。

表 4-5 三个子命令

| 子命令 | 参数 | 做什么 |
| --- | --- | --- |
| `keygen` | `<钥匙目录> [--emit <OfficialKey.cs>] [--pass <口令>]` | 生成 ECDSA 密钥对 |
| `sign` | `<私钥> <授权码> <名称> <天数> <输出.lic> [序列号] [--pass <口令>]` | 签发许可证 |
| `verify` | `<公钥> <official.lic> <授权码>` | 校验并核对授权码 |

私钥用口令加密后存盘。

`keygen` 顺手写出可内置的 `OfficialKey.cs`，并打印校验命令。

签发与校验都走共享库 `ZincXManagerShared.Verify.OfficialLicense`。

工具不联网。

## 4.7 边界与越界代价 {#s-4-7}

五层的职责是硬的，越界就会出问题。

下面几条是踩过的。

表 4-6 越界与代价

| 越界 | 后果 |
| --- | --- |
| 客户端读写服务端文件 | 换机器就崩，且绕过业务校验 |
| 服务端操作 MC 世界 | 服务端没有 MC 上下文，只能靠模组执行 |
| 模组做放行判断 | 多实例后判断各算各的，玩家一会儿能进一会儿不能 |
| 共享库塞业务规则 | 五个程序各自升级会打架 |
| 官方端写子服专属逻辑 | 官方端要服务所有子服，写死一家就废 |