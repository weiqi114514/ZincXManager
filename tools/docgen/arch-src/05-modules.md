# 第 5 章 模块体系

## 5.1 同一份清单，三处使用 {#s-5-1}

模块是功能的最小开关单位。

全系统共有 65 个模块，定义在 `ZincXManagerShared\Modules\ModuleCatalog.cs`。

这个文件是唯一真相。

服务端按它装配模块，客户端按它摆入口，配置按它写开关。

三处读的是同一份清单，所以不会出现「服务端开了、客户端没入口」。

清单的每一条是一个 `ModuleDef`。

```csharp
public sealed record ModuleDef(
    string Id,            //模块编号,配置里写的就是它
    string Title,         //给人看的名字,也是 202 包下发的名字
    string Parent = "",   //挂在哪个导航分区下,空表示自己是一级
    bool DefaultOn = true,//config.ini 里没提到时按这个来
    bool Locked = false,  //锁定项不许关,设置分区就是这种
    string LegacyKey = "");//老配置键名,升级时并过来
```

## 5.2 编号的三条写法 {#s-5-2}

编号一眼能看出它是什么。

1. 导航分区带 `nav.` 前缀，如 `nav.economy`。
2. 卡片功能是「两位分区缩写 + 点 + 名字」，如 `eco.store`、`wd.bind`。
3. 后台功能不带点，一个或两个单词，如 `chat`、`serverlist`。

分区缩写与中文名一一对应：经济 `eco`、社区 `com`、组织 `org`、好友 `fr`、管理 `mg`、功能 `af`、ZXM 管理 `az`、查询统计 `aq`、服务器管理 `as`。

编号一旦发布就不改。

配置里存的是编号，改了编号就等于把用户已关掉的模块全部打开。

要改名就改 `Title`，那只是显示文字。

## 5.3 十一个导航分区 {#s-5-3}

左侧导航是固定十一个分区。

它们自己也是模块，可以整体关掉。

表 5-1 十一个导航分区

| 编号 | 名称 | 说明 |
| --- | --- | --- |
| `nav.economy` | 经济 | 商店、银行这类跟钱有关 |
| `nav.community` | 社区 | 服务器广场、锌源广场 |
| `nav.organization` | 组织 | 个人、团队、企业三级 |
| `nav.friends` | 好友 | 好友列表与聊天，卡片最多 |
| `nav.widgets` | 小功能组 | 绑定、解绑这类小工具 |
| `nav.manage` | 管理 | 服内日常管理 |
| `nav.settings` | 设置 | 锁定项，不许关 |
| `nav.admin-server` | 服务器管理 | 白名单、服务器信息 |
| `nav.admin-function` | 功能 | 封禁、强制更新这类 |
| `nav.admin-zxm` | ZXM 管理 | 账号、注册 |
| `nav.admin-query` | 查询统计 | 查询类工具 |

`nav.settings` 带 `Locked: true`。

配置里写它也不会关掉，因为关掉设置页就没法再改回来了。

## 5.4 六十五个模块的分布 {#s-5-4}

65 个模块不是同一种东西，分成四类。

下面这张表是实际数目，按 `ModuleCatalog.cs` 与代码里的绑定类统计。

表 5-2 模块分布

| 类别 | 数目 | 谁能关 | 实体 |
| --- | --- | --- | --- |
| 导航分区 | 11 | 服主 | 客户端 `SectionModule` 子类 |
| 卡片功能 | 46 | 服主 | 客户端 `CardModule` 子类 |
| 有分区但没卡片 | 2 | 服主 | `chat`、`az.register` |
| 一级后台功能 | 6 | 服主 | 服务端 `ServerModule` 子类 |

四类相加正好 65。

「有分区但没卡片」这两个不是漏了。

`chat` 是好友聊天后端，入口在好友分区里，但它的窗口不是卡片。

`az.register` 是账号注册，走控制台命令与登录链路，界面上没有常驻入口。

服务端另有 14 个模块类，绑定其中 14 个模块号。

它们不是 65 个都有，因为纯界面分区不需要服务端代码。

表 5-3 服务端模块类与模块号

| 类 | 绑定的模块号 |
| --- | --- |
| `AccountModule` | `az.account` |
| `BanModule` | `af.ban` |
| `BindModule` | `wd.bind` |
| `ChatModule` | `chat` |
| `ConsoleModule` | `console` |
| `DataSeparationModule` | `datasep` |
| `ForceUpdateModule` | `forceupdate` |
| `FriendsModule` | `nav.friends` |
| `LoginConfirmModule` | `loginconfirm` |
| `MessageModule` | `msg` |
| `RegisterModule` | `az.register` |
| `ServerInfoModule` | `mg.server` |
| `ServerListModule` | `serverlist` |
| `WhitelistModule` | `as.whitelist` |

绑定写法是构造函数的 `base(...)`，一句话搞定。

```csharp
internal sealed class FriendsModule : ServerModule
{
    public FriendsModule() : base(ModuleCatalog.Find(ModuleIds.NavFriends)!) { }
}
```

## 5.5 三种装配强度 {#s-5-5}

模块不是只有开关两种状态。

每个模块有三种强度，区别在于「接管什么」。

表 5-4 三种装配强度

| 强度 | 服务端命令 | 客户端包 | 客户端界面 | 用途 |
| --- | --- | --- | --- | --- |
| `On` | 接管 | 接管 | 显示 | 正常功能 |
| `Half` | 接管 | 拒绝 | 隐藏 | 要人工兜底的功能 |
| `Off` | 不接管 | 不接管 | 隐藏 | 彻底关掉 |

`Half` 是给白名单、注册、绑定这类留的后路。

玩家点不动界面，但服主在控制台敲命令照样能办。

配置里存在 `modules` 键。

值是逗号分隔的编号，带 `:half` 后缀表示半加载。

```ini
modules=wd.bind:half,as.whitelist:half,msg
```

三条规则要记住。

1. 值写 `none` 表示一个都不关。
2. 分隔符认逗号、分号、竖线、空格与换行，两端同一套。
3. 同一个编号出现两次，以「关闭」为准，更严的一头赢。

第 3 条是刻意的。

混写时人最容易两边都写上，按严的算不会误开功能。

解析与拼装都由 `ModuleModes` 做，服务端与客户端共用。

## 5.6 关掉一个模块会发生什么 {#s-5-6}

三件事同时发生。

第一，客户端不再显示入口。

服务端在 202 包里下发本次关掉的模块清单，客户端照着隐藏，已经打开的窗口自己关。

第二，该模块的命令从命令表里消失。

归属由 `ModuleRules.CommandOf` 按命令名查，查不到归属的命令不受任何模块控制。

第三，发给它的包一律回错。

回复内容是 `err|该功能已关闭:<名称>`，请求仍走原来的回复包，不会超时。

第 5.5 节说的 `Half` 只挡第二、三件事里的「包」这一项。

## 5.7 归属表怎么维护 {#s-5-7}

命令与包都要知道「我属于哪个模块」。

两张表写在 `ZincXManagerShared\Modules\ModuleRules.cs`。

1. `_commandOwner`：命令名 → 模块编号，31 条。
2. `_packetOwner`：协议号 → 模块编号，63 条。
3. `_replyOf`：请求包 → 结果包，22 条，用来在模块关掉时回错。

包归属覆盖好友、登录确认、消息、聊天、强制更新、服务器列表、控制台几组。

新加命令或新加包，必须在同一张表里补一行。

漏补的后果是静默的：命令照常可用，模块关掉也关不住它。

好友功能的 27 个包全部挂在 `nav.friends` 下。

关掉好友分区，这 27 个包一起回错，不需要逐个判断。

## 5.8 客户端怎么摆入口 {#s-5-8}

客户端有两个抽象类，对应两种入口。

1. `SectionModule`：左侧导航的一个分区。
2. `CardModule`：分区里的一张卡片。

`ModuleRegistry` 在启动时把它们按顺序建好，总数是 11 加 46。

卡片的分区归属写在构造函数的 `base(...)` 里，与 `ModuleCatalog` 的 `Parent` 一致。

界面不自己判断开关。

入口是否出现，只看服务端下发的模块清单。

这样加一个新模块不用改界面逻辑，两边都读同一份清单。