# 第 7 章 数据与落盘

## 7.1 文件在哪

子服端的数据全在程序目录下。

不写注册表，不写用户目录，换机器只要拷整个目录。

表 7-1 主要文件

| 文件 | 格式 | 内容 | 谁写 |
| --- | --- | --- | --- |
| `config.ini` | 键值文本 | 本服全部配置 | 服主与 `config` 命令 |
| `users.ini` | 键值文本 | 账号表 | 账号模块 |
| `bans.json` | JSON | 封禁名单 | 封禁模块 |
| `messages.json` | JSON | 消息与公告 | 消息模块 |
| `BindUser.txt` | 按行 | 绑定表 | 绑定模块 |
| `PersistentLogin.txt` | 按行 | 免确认名单 | 登录确认模块 |
| `Friends.dat` | 按行 | 好友关系 | 好友模块 |
| `Cursors.dat` | 按行 | 补发游标 | 消息模块 |
| `Requests.dat` | 按行 | 待办请求 | 登录确认模块 |
| `PendingRemarks.dat` | 按行 | 待写备注 | 好友模块 |
| `UserList.dat` | 按行 | 用户清单 | 官方端与子服端 |
| `nextid.txt` | 单值 | 下一个编号 | 多处 |
| `countdataseparationkey.ini` | 键值文本 | 分离键的编号表 | 数据分离模块 |
| `official.lic` | 许可证 | 官方授权 | 许可证工具 |

日志三个文件，都在 `logs` 下。

表 7-2 三个日志

| 文件 | 内容 |
| --- | --- |
| `logs\MLog*` | 主日志，启动与业务 |
| `logs\CClient*` | 客户端日志 |
| `logs\Cmd*` | 命令执行记录 |

三个都带启动时间后缀，不覆盖旧文件。

## 7.2 唯一的读写层

所有文本文件都走 `ZincXManagerShared.FileIO.ZFile`。

它只做四件事：打开、按行读、按键值读、按字节读。

```csharp
public bool FileOperate(string fileName, string mode);  // 打开或新建
public List<string> ReadFileTxt();                      // 按行读，空文件返回空列表
                                        // 键值读：跳过空行与 # ; 注释
public byte[]? ReadFileBin();                           // 读字节，失败返回 null
```

统一走一层有三个好处。

一是编码与换行只有一处处理。

二是注释规则统一，`#` 与 `;` 都算注释。

三是日志对象也由这一层持有，退出时能统一关。

## 7.3 配置键

`config.ini` 的键有 29 个，分五组。

键名全小写，点号只用在少数键里。

表 7-3 配置键

| 组 | 键 | 作用 |
| --- | --- | --- |
| 身份 | `name` | 本服名称 |
| 身份 | `linkname` | 对外显示名 |
| 身份 | `servercode` | 服编号 |
| 身份 | `configver` | 配置版本，升级用 |
| 官方 | `connectOS` | 是否连官方端 |
| 官方 | `ozname` | 官方端里的服名 |
| 官方 | `ozip` / `ozport` | 官方端地址与端口 |
| 官方 | `osuser` / `oshash` / `oslevel` | 官方账号、口令摘要、等级 |
| 官方 | `officialcheck` | 对端不是官方就断开 |
| 端口 | `czport` | 客户端接入端口，默认 21000 |
| 端口 | `zxmmapi` | 模组通道地址，默认 127.0.0.1:21200 |
| 端口 | `zxmmtoken` | 模组通道令牌 |
| 消息 | `msgdays` | 消息保留天数，默认 7 |
| 消息 | `srvmsgdays` | 服务端消息保留天数 |
| 消息 | `backgetcount` | 一次补发多少条 |
| 消息 | `squarename` | 广场名 |
| 限速 | `packetrate` | 每秒包数上限 |
| 限速 | `loginrate` | 每分钟登录尝试上限 |
| 功能 | `modules` | 模块开关名单 |
| 功能 | `forceupdate` | 强制更新开关 |
| 功能 | `minversion` | 允许的最低客户端版本 |
| 功能 | `bindmax` | 一个账号最多绑几个 |
| 功能 | `confirmalways` | 每次都弹确认 |
| 功能 | `machine.require` | 机器码必填 |
| 功能 | `persistdays` | 免确认有效天数 |
| 数据 | `data-separation` | 是否按服分目录 |
| 数据 | `data-separation-list` | 分离哪些键 |

键缺失时不会崩。

登录链路必需的键会问一次，答完写回文件。

其余键用默认值并记一条日志。

## 7.4 多服数据分离

一个子服端可以服务多个 MC 服。

数据分离就是把绑定表按服拆成多份。

开关是 `data-separation`，改完要重启。

拆哪些键由 `data-separation-list` 决定，写的是键号。

键号与含义的对应表在 `countdataseparationkey.ini`。

例如写 `4` 表示只分离绑定表。

```ini
data-separation=1
data-separation-list=4,1
```

分离之后，目录按服分开。

好处是一个服删档，不影响别的服。

代价是切服逻辑变复杂，编号要从服上下文拿。

进服事件依赖这张分区表。

所以模组通道必须等模块装配完再启动，见第 4.3 节。

## 7.5 落盘时机与三个坑

什么时候写盘，代码里有明确分工。

1. 配置改动：命令改完立刻写回。
2. 消息：按条写，落的是追加。
3. 绑定与名单：改一条写一次。
4. 日志：按行刷新，不攒批。

下面三条是踩过的坑。

第一，改配置不关进程会读到旧值。

文件被占用时写回会失败，报 `ReplaceFileW` 的 `EIO`。

第二，解绑或改绑后要同时清两处。

`PersistentLogin.txt` 与内存里的免确认表都要清。

只清一处，旧玩家仍能免确认进服。

第三，日志不能当日志之外的输出。

控制台打印只用于启动横幅，其余一律走 `Logger`。

否则生产环境关掉窗口，信息就丢了。

## 7.6 官方端的落盘

官方端也只用文件，不用数据库。

账号、头像、消息归档各一个文件。

跨服转运的消息只存一份，按目标服建索引。

这样查历史走一次读，不用扫全表。