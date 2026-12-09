# 第 9 章 附录

## 9.1 源码地图 {#s-9-1}

看代码从入口文件开始最省时间。

表 9-1 源码地图

| 想看什么 | 去哪 |
| --- | --- |
| 客户端启动 | `ZincXManagerClient\Program.cs` |
| 客户端界面 | `ZincXManagerClient\Views`、`ViewModels` |
| 客户端模块入口 | `ZincXManagerClient\Modules` |
| 子服端启动 | `ZincXManagerServer\Program.cs` |
| 子服端模块 | `ZincXManagerServer\Modules` |
| 子服端插件 | `ZincXManagerServer\Plugins` |
| 模组通道 | `ZincXManagerServer\Zxmm\ZxmmApi.cs` |
| 聊天宿主启动 | `ZincXManagerChat\Program.cs` |
| 协议常量 | `ZincXManagerShared\Network\Protocol.cs` |
| 报文格式 | `ZincXManagerShared\Network\Packet.cs` |
| 会话加密 | `ZincXManagerShared\Security\SessionCrypto.cs` |
| 模块清单 | `ZincXManagerShared\Modules\ModuleCatalog.cs` |
| 模块规则 | `ZincXManagerShared\Modules\ModuleRules.cs` |
| 插件契约 | `ZincXManager.PluginApi` |
| 模组本体 | `ZincXManagerMod\src\main\java` |

## 9.2 名词表 {#s-9-2}

同一个东西在不同地方叫法不同，这节统一。

表 9-2 名词

| 名词 | 指什么 | 别称 |
| --- | --- | --- |
| 子服端 | 单台 MC 服务的 ZXMS 进程 | 子服、ZXMS |
| 官方端 | 账号与转运服务 | ZXMOS |
| 客户端 | 玩家界面 | ZXMC |
| 模组 | 进服侧的 NeoForge 模组 | ZXMM |
| 宿主 | 承载插件的子服端 | — |
| 模块 | 内置功能的开关单位 | — |
| 插件 | 外来代码扩展 | — |
| 半加载 | 拒绝客户端包但保留命令 | Half |
| 广场 | 多服共享的消息区 | — |
| 免确认 | 短时内不再弹确认 | — |

## 9.3 协议码怎么看 {#s-9-3}

协议号是五位，分成两段。

前两位是功能段，后三位是段内序号。

表 9-3 协议段

| 段 | 范围 | 干什么 |
| --- | --- | --- |
| 01 | 1000 到 1999 | 服务端上线与握手 |
| 02 | 2000 到 2999 | 身份与配置下发 |
| 03 | 3000 到 3999 | 客户端上线 |
| 04 | 4000 到 4999 | 好友与消息 |
| 05 | 5000 到 5999 | 通知、推送、历史 |
| 06 | 6000 到 6999 | 账号、登录确认、绑定 |

具体每一个码见第 3.3 节的全表。

读法举例：`5010` 是第五段第十个，属于通知与推送那一组。

## 9.4 出错先查什么 {#s-9-4}

按症状给入口，不按模块给。

表 9-4 常见症状

| 症状 | 先查 |
| --- | --- |
| 客户端连不上 | 21000 有没有监听、`czport` 对不对 |
| 一进服就断 | 登录确认链路、官方端 25000 通不通 |
| 踢不到人 | 21200 通道与令牌，看是否回了 `err` |
| 功能入口不见了 | 202 包里的模块清单、`modules` 键 |
| 命令查不到 | 模块是不是被关了、`ModuleRules` 有没有归属 |
| 插件不上场 | `plugin errors`，按错误码查第 6.7 节 |
| 消息补不回来 | 游标文件与保留天数 |

## 9.5 三个容易混的事 {#s-9-5}

第一，模块关掉不等于插件关掉。

模块是内置功能，插件是外来代码，两套开关互不影响。

第二，客户端隐藏入口不代表服务端拒绝。

两者都做才算关干净：202 包下发清单，服务端不接管对应包。

只做前者，改一个包就能绕过。

第三，模组只执行不判断。

它不缓存名单、不自己决定放行。

所有判断在子服端，模组只负责上报事件与执行被调用的方法。