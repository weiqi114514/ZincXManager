# 第 4 章 模块：功能怎么装、怎么关

这一章说清模块是一条声明怎么变成一段功能、关掉之后命令和包会得到什么回答。

## 4.1 模块是什么 {#s-4-1}

模块是一条纯静态声明，只有数据，没有行为（`ModuleCatalog.cs:6-9`）。

| 字段 | 含义 |
| --- | --- |
| Id | 模块编号，见 `ModuleIds` |
| Title | 中文名，控制台清单与客户端提示都用它 |
| Parent | 父模块编号，父关子一起关 |
| DefaultOn | 首次启动没旧配置时是否默认开 |
| Locked | 锁死，写进禁用名单也会被剔除 |
| LegacyKey | 旧开关的配置键名，首次启动用来迁移 |

声明共 65 条，顺序就是控制台清单的显示顺序（`ModuleCatalog.cs:35-119`，`All` 从 `:32` 起）。

| 分区 | 条数 | 代码坐标 |
| --- | --- | --- |
| 导航 | 11 | `ModuleCatalog.cs:35-45` |
| 经济 | 2 | `ModuleCatalog.cs:48-49` |
| 社区 | 2 | `ModuleCatalog.cs:52-53` |
| 组织 | 3 | `ModuleCatalog.cs:56-58` |
| 小功能组 | 1 | `ModuleCatalog.cs:61` |
| 管理 | 4 | `ModuleCatalog.cs:64-67` |
| 服务器管理 | 10 | `ModuleCatalog.cs:70-79` |
| 功能 | 9 | `ModuleCatalog.cs:82-90` |
| ZXM 管理 | 12 | `ModuleCatalog.cs:93-104` |
| 查询统计 | 4 | `ModuleCatalog.cs:107-110` |
| 后台功能 | 7 | `ModuleCatalog.cs:113-119` |

编号形如 `nav.friends`、`af.ban`、`az.account`（`ModuleIds.cs:22`、`ModuleIds.cs:144`、`ModuleIds.cs:155`）。

七个后台功能没有前缀：`chat`、`forceupdate`、`datasep`、`loginconfirm`、`msg`、`console`、`serverlist`（`ModuleIds.cs:207-225`）。

服务端只为 14 个业务模块写了模块类（另有 1 个基类 `ServerModule`，`ServerModule.cs:37`）。其余是纯客户端入口，服务端不装（`ModuleCatalog.cs:32-119`、`ModuleRegistry.cs:33-49`）。

两端读同一份声明，开关名单只有一份。客户端按清单隐藏入口，不自己判断功能。

## 4.2 三种强度 {#s-4-2}

模块有三种状态，行为差别很大（`ModuleRegistry.cs:15`）。

| 状态 | 服务端装不装 | 命令 | 客户端包 |
| --- | --- | --- | --- |
| 开 | new 并调 OnLoad | 可用 | 正常处理 |
| 半加载 | 只 new，不调 OnLoad | 可用 | 一律回 err |
| 关 | 连类都不 new | 回「已关闭」 | 回 err |

配置写在 `modules=` 里，键名 `modules`（`ModuleModes.cs:32`）。

- 关闭的写编号本身。
- 半加载的写 `编号:half`。
- 全开或全空写 `none`。

规则在 `ModuleModes.cs:50-88`，后缀常量见 `ModuleModes.cs:35`、`ModuleModes.cs:38`。

同一编号同时出现时，关闭优先（`ModuleModes.cs:50-88`）。

写回配置时按声明顺序排，不按你写的顺序（`ModuleModes.cs:95-111`）。

改开关要重启 ZXMS 才生效，运行期不热重载（`ModuleRegistry.cs:18`）。

半加载的用途：留住控制台命令做排查，同时挡住客户端请求。

## 4.3 装配步骤 {#s-4-3}

`ModuleRegistry.Load` 按固定顺序走（`ModuleRegistry.cs:104-193`）。

1. `modules` 缺失就按 `DefaultOn` 写一份（`ModuleRegistry.cs:113-117`、`ModuleRegistry.cs:481-514`）。
2. 把名单解析成开、半加载、关三态（`ModuleRegistry.cs:119`）。
3. 丢掉不认识的编号（`ModuleRegistry.cs:125`、`ModuleRegistry.cs:517-533`）。
4. 锁死模块不能关，写进禁用名单也剔除（`ModuleRegistry.cs:126`、`ModuleRegistry.cs:536-556`）。
5. 父模块关了就带着子模块一起关（`ModuleRegistry.cs:137`、`ModuleRegistry.cs:559-575`）。
6. 清洗后的名单回写配置文件（`ModuleRegistry.cs:129-135`）。
7. 按三态装配：关跳过，半只 new，开再调 OnLoad（`ModuleRegistry.cs:147-185`）。
8. 写一行汇总日志，提醒改开关要重启（`ModuleRegistry.cs:187-192`）。

插件系统晚一步起，模块号是 `fn.plugin`（`Program.cs:2205-2216`、`ModuleIds.cs:150`）。

插件自己的加载、热重载在插件章节，见[插件契约](../plugins/contract.md)。

## 4.4 归属表 {#s-4-4}

`ModuleRules` 只回答归属，不做开关判断（`ModuleRules.cs:7-11`）。

| 表 | 条数 | 回答什么 | 代码坐标 |
| --- | --- | --- | --- |
| 命令 → 模块 | 31 | 这条命令归谁 | `ModuleRules.cs:15-60` |
| 包 → 模块 | 63 | 这个包归谁 | `ModuleRules.cs:63-145` |
| 请求 → 应答 | 22 | 关闭时该回哪个包 | `ModuleRules.cs:151-186` |

基础命令与核心包不在表里，永远可用（`ModuleRules.cs:14`、`ModuleRules.cs:62`）。

核心包指握手、会话、账号身份这几类。它们不随模块开关消失。

单向包没有配对结果包，关闭时直接丢，不回话（`ModuleRules.cs:147-150`）。

查询出口三个：`CommandOf`、`PacketOf`、`TryGetReply`（`ModuleRules.cs:189-198`）。

号段与模块的对应关系见 [第 3 章协议](./03-protocol.md#s-3-4)。

## 4.5 关掉之后回什么 {#s-4-5}

命令走关闭路径时，回「该功能已关闭:中文名(编号)，重启前无法使用」（`ModuleRegistry.cs:196-210`）。

包走关闭路径时，有配对结果包就回 `err|该功能已关闭:中文名`（`ModuleRules.cs:201`）。

半加载收到的客户端包，措辞相同，也回 err（`Program.cs:1299-1309`）。

单向包没有结果包，服务端只记日志，不回复（`ModuleRules.cs:147-150`）。

超速的包先被丢掉，轮不到模块判断（`Program.cs:1288-1294`）。

## 4.6 父子、锁死与旧键迁移 {#s-4-6}

父关子关是硬规则。父模块关掉，子模块的「开」不生效（`ModuleRegistry.cs:559-575`）。

子模块编号由 `ChildrenOf` 现算，不另存一张表（`ModuleCatalog.cs:141-150`）。

锁死模块只有一个：`nav.settings`（`ModuleCatalog.cs:41`）。

默认关闭的有两个：`forceupdate` 与 `datasep`（`ModuleCatalog.cs:114-115`）。

旧键迁移只做一次，三个旧键各对应一个模块（`ModuleCatalog.cs:113-115`、`ModuleRegistry.cs:481-514`）。

| 旧键 | 迁到 |
| --- | --- |
| `chatenabled` | `chat` |
| `forceupdate` | `forceupdate` |
| `data-separation` | `datasep` |

迁移结果写进 `modules=`，之后旧键不再读。

模块清单的输出格式在 `ModuleRegistry.cs:239-300`，含「开(下次关)」这类待生效标记。

<!-- generated from tools/docgen/arch/zxms/04-modules.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
