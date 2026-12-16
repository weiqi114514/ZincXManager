# ZXMM —— ZincXManager 登录验证模组

把「玩家进服」这件事报给子服务端 **ZXMS**，放行与否由 ZXMS 判断；ZXMM 只上报事件、只执行 ZXMS 调用的方法。

- 游戏版本：**Minecraft 1.21.1**
- 模组加载器：**NeoForge 21.1.264**（1.21.1 对应的版本号）
- 只有服务端逻辑，玩家不需要装

## 进服流程

1. 玩家进服，模组发一行 `evt|joined|玩家名|IP`（登录阶段更早还有一行 `evt|joining|玩家名|IP`）
2. ZXMS 自己比对登录数组与持久登录表，决定放行还是踢人；ZXMM 不判断、不缓存、不落盘
3. 要踢人时 ZXMS 走同一个通道发 `req|<id>|kick|玩家名`，按回执收结果

| 回执 | 意思 | 谁看 |
|---|---|---|
| `res\|id\|ok\|结果` | 执行成功 | ZXMS |
| `res\|id\|err\|原因` | 执行失败（例如踢不到人） | ZXMS |

连不上的时候登录阶段的事件不攒队列，直接丢；ZXMS 那边按 `check.offline` 的语义兜底。

## 配置文件

服务端目录下 `config/zxmm.properties`（第一次启动自动生成）：

```properties
# 本服编号：9 位正整数，首次启动生成后写回；0 = 还没生成
server.id=0

# 本服显示名：可空，留空由 ZXMS 用编号兜底显示
server.name=

# ZXMS 连进来的地址。默认只听本机；改成 0.0.0.0 等于把「踢人」接口开到公网
api.host=127.0.0.1
api.port=21200

# 和 ZXMS 的共享令牌：两边都填才校验，空 = 不校验
api.token=

# 总开关：false = 完全不校验（调试用）
check.enabled=true

# 连不上 ZXMS 时：0 = 照常放行；1 = 拒绝登录（默认）。连上了但 3 秒没结论也按「连不上」算
check.offline=1

# 控制台执行方式：0 = ZXMM 桥接（21200 直接执行），1 = RCON。这里只上报给 ZXMS 对齐，ZXMM 不按它判断
console.mode=0
```

旧键 `zxms.host`、`zxms.port`、`check.remember`、`check.failopen`、`check.grace` 已经删掉：启动时读到就从文件里删掉，不再生效。ZXMM 不保存确认名单，确认状态全在 ZXMS 那边。

## 代码结构

`src/main/java/com/zincxmanager/zxmm/`：

| 文件 | 作用 |
|---|---|
| ZxmmMod.java | NeoForge 主类：注册事件、启动 21200 监听 |
| ZxmmApi.java | 21200 专用通道：收 `req` 分发方法、发 `evt`/`res`，改游戏状态回主线程 |
| ZxmmConfig.java | 读写 `config/zxmm.properties` |
| ConsoleBridge.java | 替 ZXMS 执行一条服务器命令，把这段时间的日志当输出捞回来 |
| ConfigFileWriter.java | 改服务器目录下某个配置文件里的一个键，键不存在就追加 |
| LoginCheckFeature.java | configuration 阶段的登录检查，上报 `evt\|joining` |

## 怎么编译

NeoForge 模组必须在「官方映射」下重映射 MC 才能编译，这一步官方只提供了 Gradle 插件，所以还是要有 Gradle 工程。最小 `build.gradle`：

```groovy
plugins {
    id 'java'
    id 'net.neoforged.moddev' version '2.0.78'
}

java {
    toolchain.languageVersion = JavaLanguageVersion.of(21)
}

neoForge {
    version = "21.1.264"
}

// 依赖下载走国内镜像（maven.neoforged.net 直连常常超时）
repositories {
    maven { name = 'QLU-BMCLAPI'; url = uri('https://mirrors.qlu.edu.cn/bmclapi/') }
    maven { name = 'Minecraft';   url = uri('https://libraries.minecraft.net/') }
    mavenCentral()
}
```

`gradle.properties`：

```properties
org.gradle.java.home=G:/jdk21
```

然后 `gradlew build`，产物在 `build/libs/ZXMM-b0.5.0.jar`，丢进服务端 `mods/` 即可。

> 如果 Gradle 还去连 `maven.neoforged.net` 超时，可以在 `gradle.properties` 里配代理（`systemProp.http.proxyHost` / `systemProp.http.proxyPort`），或者给 Gradle 全局 init 脚本里加同一个镜像。

### 不用 Gradle 行不行

不行得很彻底：MC 1.21.1 的 jar 是混淆的，必须先按官方映射重映射才能对得上 `net.minecraft.*` 里的类名，而 remap 这一步只有 Gradle 插件给做好了。手搓等价于自己实现一遍 remapper，不比装个 Gradle 省事。
## 和 ZXMS 的协议

一条 TCP 长连接，UTF-8、一行一条，没有二进制包头，也没有协议号。默认端口 **21200**，只监听 `127.0.0.1`，由 ZXMS 主动连上来并一直保持；断线后按 ZXMS 侧 `zxmm.reconnect`（默认 1 分钟）一直重连。

| 行格式 | 方向 | 负载 |
|---|---|---|
| `hello\|令牌` | ZXMS → ZXMM | 令牌为空时不校验 |
| `id\|本服编号\|本服名称` | ZXMM → ZXMS | 握手应答 |
| `evt\|joined\|玩家名\|IP` | ZXMM → ZXMS | 进服事件 |
| `evt\|joining\|玩家名\|IP` | ZXMM → ZXMS | 登录阶段事件，ZXMS 在 3 秒内给结论 |
| `evt\|console\|文本` | ZXMM → ZXMS | 只在 `console.tap` 订阅后发 |
| `req\|id\|方法\|参数…` | ZXMS → ZXMM | 调用方法 |
| `res\|id\|ok\|结果` | ZXMM → ZXMS | 成功回执 |
| `res\|id\|err\|原因` | ZXMM → ZXMS | 失败回执 |

方法：`kick` / `list` / `info` / `say` / `online` / `console` / `config` / `console.tap` / `inv` / `give` / `take` / `ping`；其它名字回 `err|没有这个方法: x`。参数里的竖线发送前换成 `/`。
