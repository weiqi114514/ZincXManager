---
title: 插件运维
description: 面向服主：插件放哪、怎么开关、命令与状态文案、排错。
---

# 插件运维

> 面向服主：看完能独立装、关、换、查。字段怎么填看 [MANIFEST.md](manifest)，写插件看 [AUTHOR.md](author)，错误码全表看 [CONTRACT.md](contract)。

## 一、插件放在哪 {#p-ops-1}

1. 目录固定是 `<ZincXManagerServer.exe 所在目录>/Plugin`，不看 `config.ini`、不看当前工作目录。
2. 目录不存在不报错，启动时自动创建 `Plugin/` 与 `Data/Plugin/`。首次创建在主日志各记一行：`[plugin] 已创建插件目录：<路径>`、`[plugin] 已创建插件数据目录 <路径>`。这两步在 `OpenLog` 之后执行，早于插件模块判定，模块 `fn.plugin` 关着也会创建；创建失败只记 Error，不挡启动。
3. 一个包两种形态，二选一：
   - zip：扩展名 `.zip`（大小写不敏感），`plugin.json` 必须在 zip 根，多套一层目录报 `E101`。
   - 目录：`Plugin/` 下任意子目录算一个包，`plugin.json` 放该目录根，例如 `Plugin/hello/`。
4. 只扫一层，不递归；名字以 `.` 开头的条目直接跳过。
5. `Temp/.cache/` 与 `Temp/.tools/` 是宿主编译自用，不在 `Plugin/` 里，别往里放插件。`Temp/.cache/` 存编译缓存（`<id>-<源码哈希前8位>.dll`），`Temp/.tools/` 放契约引用程序集；两者都在 `<ZXMS 根>/Temp/` 下，由宿主首次用到时新建，整个 `Temp/` 删掉是安全的。`Temp/.tools/` 不可写时，宿主向主日志记一条 Warning `[plugin] Temp/.tools 不可写，改用宿主目录：…`，契约程序集副本回落到宿主目录（`AppContext.BaseDirectory`）仍可用；两处都不可用报 `E130`。
6. 插件自己的落点都在宿主目录下：插件包在 `Plugin/<id>/`；配置在 `Config/<id>.ini`；数据在 `Data/Plugin/<id>/`；日志在 `logs/plg/<id>/<id>-<yyyy-MM-dd_HH-mm-ss>.log`。启动只创建 `Plugin/` 与 `Data/Plugin/` 两个根，`Data/Plugin/<id>/` 由插件第一次调用 `CreateDat` 或 `CreateFolder` 时创建（读写方法不建文件也不建目录），`logs/plg/<id>/` 由插件首次写日志时创建。

## 二、开关 {#p-ops-2}

1. **手改文件名不是开关**。发现阶段只认 `.zip` 与目录，别的后缀只是让包从列表里消失，不产生状态行、不记日志。
2. 只有 `.dis` 算关闭，而且是 `plugins disable` 的结果。改成 `.off` / `.disabled` 之类不算关闭，`plugins enable` 也装不回来，只能手改回原名。
3. 开与关并存（`qqbot.zip` 与 `qqbot.zip.dis` 同时在）按错误处理：开的那份拒收，状态「未通过检查：E103」，日志点名两个文件名。删掉一个即恢复。
4. 运行期开关就是命令：关 `plugins disable <id>`、开 `plugins enable <id>`、强制关加 `-f`。zip 形态改名，目录形态只记内存态，重启后恢复。
5. 想让某个包彻底不出现（不产生关闭状态）：移出 `Plugin/`（推荐）、名字前加点、或改掉扩展名。
6. 真正的总开关是模块 `fn.plugin`（模块清单里叫「插件系统」，父模块「功能」）。`config.ini` 的 `modules=` 是**禁用名单**，写编号即禁用：关 `modules=fn.plugin`，开就整行 `modules=none` 或不写。改用它配套的命令 `module on fn.plugin` / `module off fn.plugin`，改完必须重启 ZXMS。
7. 模块关着时不扫目录、不编译、不装配；除首次自动创建 `Plugin/` 与 `Data/Plugin/` 的两条创建日志外，不产生其他 `[plugin]` 日志。`plugins` 与 `reload` 照样能敲，子命令回 `[plugin] 插件系统未启用（模块 fn.plugin 关闭）`。

## 三、装、升级、卸载 {#p-ops-3}

| 想做什么 | 怎么做 |
|---|---|
| 装（重启） | 把 `xxx.zip` 或目录 `xxx/` 放进 `Plugin/`，重启 ZXMS |
| 装（不重启） | 包放进 `Plugin/` 后敲 `reload`，全量重扫会重新枚举目录 |
| 改源码看效果 | 目录形态改完 `.cs` 敲 `reload <id>`，包要 `hotReload: true` |
| 升级 | 换包 + `reload <id>`（或 `reload`）；仅 `hotReload: true` 的插件可在运行期升级，`false` 要重启 ZXMS。宿主读完包立刻关句柄，覆盖文件本身没有锁 |
| 卸载 | `plugins disable <id>`（运行期，留状态行）或移出 `Plugin/` + 重启（什么都不留） |

同 id 多份一律全拒：按清单的 `id` 判，不管形态组合，关着的那份也算出现。报 `E103` 并点名每一份，一个都不进——想只留一份就先删掉多余的包。

## 四、命令一览 {#p-ops-4}

命令全是裸名，在控制台提示符后直接敲。宿主没有 `/zxm` 前缀，敲 `/zxm plugins` 只会得到「未知命令」。

| 敲什么 | 干什么 |
|---|---|
| `plugins` | 每个插件一行 `[plugin] {id} {版本} {状态}`；版本取自清单，没过门禁显示 `-`；`hotReload` 为 false 的行尾多 ` (不热重载)` |
| `plugins info <id>` | 八项：名称（名称优先，后跟 id）、简介、版本、加载器版本、热重载、前置、后置、包含库 |
| `plugins mem` | 列占着内存的插件与体积，末行合计；已关闭但没回收的行尾带 `⚠ 已关闭但未回收` |
| `plugins errors` | 最近 20 条失败记录，每条带码、中文名、位置、源码行与说明 |
| `reload` | 全量重扫：`hotReload` 为 false 的跳过重载并报 info，其余卸掉再重新发现 |
| `reload <id>` | 只重编重载一个，先编后卸；任一步失败都「旧实例继续服役」 |
| `plugins disable <id>` | 当场关闭，并沿 `requires` 级联停下游 |
| `plugins disable <id> -f` | 强制关：跳过作者的 `Exit` / `Dispose` / `Track`，直接卸装配上下文 |
| `plugins enable <id>` | 装回原名 → 重新过门禁 → 编译载入 → 拉起因此可用的下游 |
| `plugins enable <id> -f` | 同上，并跳过死循环扫描 |
| `config` | 进全局配置模式，操作 `config.ini` |
| `config <id>` | 进该插件的配置模式，操作 `Config/<id>.ini` |
| `#list` | 列出配置项（按分组，`---组名---` 到 `---组名-END---`）；全局配置模式与普通命令模式都能用 |
| `#list <分组名>` | 只列指定分组的配置项；分组不存在回「没有这个分组:…（#list 看全部）」 |
| `#help` | 列出配置模式下的全部专属指令：`#grouplist`、`#help`、`#list`、`#list <分组名>`，排版同正常 help；带参数只回用法 |
| `#grouplist` | 逐行输出「组名 N个配置项」，数量含只读项与敏感项，模块未开启的组不显示；没有可见组回「没有配置项」；带参数只回用法 |
| `help plugins`、`help reload` | 打用法 |

子命令缺 id 时回一行用法；id 打错回 `[plugin] 没有这个插件：{id}` 并紧跟整份列表。

`plugins info` 的「简介」行取清单 `description`，写空串时显示 `无`。

`config <id>` 的插件配置模式：表格五列（中文名 / 键名 / 当前值 / 类型 / 作用），作用列恒打 `-`、类型按值推断；输入只认 `<键名|中文名> <键值>` 与 `exitc`；**只能改已有的键**，不能增删；文件里没有的键要加，只能由插件自己调 `ctx.Config.Set`。

全局配置模式（`config`）支持 `#list`、`#list <分组名>`、`#help`、`#grouplist` 四条：`#help` 按正常 help 的排版列出配置模式下的全部专属指令；`#grouplist` 逐行输出「组名 N个配置项」，默认配置下 10 行（`msg 3个配置项` 开头，`zxms 13个配置项` 结尾，含 `net 1个配置项`）；`#help`、`#grouplist` 带任何参数只回 `[Warn]` 用法且不打正文，尾随空格按无参处理；没有可见组时 `#grouplist` 回「没有配置项」。`#list`、`#help`、`#grouplist` 和普通命令一样直接注册，正常命令模式下也能敲（正常 `help` 顶层会多出 `#help`、`#grouplist` 两行）。插件配置模式（`config <id>`）不支持这四条，`#` 开头的行按未知配置项拒绝。

## 五、状态文案 {#p-ops-5}

`plugins` 列表里每一行的状态取自这里，逐字：

| 文案 | 含义 |
|---|---|
| `运行中` | 正常 |
| `待编译` | 排队或正在编译 |
| `编译失败：E1xx` | 编译或进入失败，缺省 `E130` |
| `未通过检查：E1xx` | 包结构、清单、身份或契约检查没过，缺省 `E102` |
| `已关闭` | 被 `plugins disable` 关掉 |
| `已关闭（强制）` | 被 `-f` 强制关掉 |
| `卸载残留（内存未释放，重启后彻底卸载）` | 关了但装配上下文没回收 |
| `临时禁用：缺前置 {id}` | `requires` 点名的前置没装 |
| `临时禁用：上游已关闭 {id}` | 前置关着 |
| `临时禁用：前置 {id} 版本 {实际}，要求 {要求}` | 前置版本不满足 |
| `临时禁用：上游编译失败 {id}（E130）` | 前置编译失败 |
| `临时禁用：上游未就绪 {id}` | 前置还没就绪 |

「临时禁用」只存内存、不落盘，下次启动按当时情况重算。

## 六、热重载与级联 {#p-ops-6}

1. `hotReload` 只管**加法**：为 `false` 时 `reload <id>` 与 `plugins enable` 直接拒，包不动、状态不变，提示「请重启 ZXMS」；裸 `reload` 跳过它（已运行实例保持运行），并报一条 info：`[plugin] {id} 已跳过重载：hotReload 为 false，不允许热重载`。
2. **减法不受限**：`plugins disable` 不读 `hotReload`，为 `false` 的包照样关得掉——这正是它的用途。
3. 级联两向：关前置 → 沿 `requires` 把下游逐个停下，落「临时禁用：上游已关闭」；启用前置 → 一次拓扑传播，把因此可用的下游重新拉起。
4. 声明顺序不决定加载顺序：拓扑分层，同层按 id 字典序。依赖判定只存内存，一个字都不落盘。

## 七、常见问题 {#p-ops-7}

**打出「插件系统未启用」**：不是没有插件，是模块 `fn.plugin` 关着或半加载。用 `module list` 确认，`module on fn.plugin` 后重启。

**插件卡在「临时禁用」**：先看上游在 `plugins` 里是不是「运行中」。上游是「未通过检查」或「编译失败」就先修上游；上游没装就补包。

**出现「卸载残留」**：插件自己起了线程、留了委托或静态字段，宿主卸不掉。记录后重启，重启后该插件被彻底卸载；强制关（`-f`）产生的残留文案是「强制关闭后内存仍未释放，重启后彻底卸载」。

**包坏了怎么查**，按信息量从大到小：

1. 敲 `plugins`，找那行的 `未通过检查：E1xx` 或 `编译失败：E1xx`；显示 `-` 说明连清单都没过。
2. 日志搜 `{id} 未通过检查：`（带码与详情）与 `{id} 编译失败：`（带码、详情、耗时）。
3. 日志前缀别混。主日志 `logs\MLog\ZXMS<yyyy-MM-dd_HH-mm-ss>.log` 里：`[plugin] …` 出自注册表、编译器、配置面与数据面（如 `Program.cs` 的死循环检测范围、`Temp/.tools 不可写`、契约程序集就位、创建插件数据目录及失败提示、插件 id 非法）；`[plugin] {id} …` 出自注册表与命令（未通过检查、编译失败、临时禁用、重载、开关、本次启动）；`[plugin:{id}] …` 出自编译器、配置面与加载上下文（缓存命中、编译完成、配置写入、卸载残留），另含『前置服务调用失败』（`PluginHost.cs:537`）。插件代码自己写的日志走插件日志 `logs\plg\{id}\{id}-<yyyy-MM-dd_HH-mm-ss>.log`，行格式 `[Info] [HH:mm:ss] [类名/线程] [{id}] 文本`；插件的进入、退出、强关、`Exit` / `Dispose` / 撤销资源抛异常也记在自己的插件日志里；插件日志不进主日志。插件日志器写文件失败时，首次在主日志记一条 `[Warn]` 级 `[hello] 插件日志写入失败，检查目录权限：…`（`hello` 换成插件 id）。
4. 详情里的位置是合成路径：zip 形态 `{id}.zip!{包内路径}`，目录形态 `{id}/!{包内路径}`，本机绝对路径不会出现。

**缓存什么时候失效**：缓存键是源码内容、注入的契约文本、包内 `lib/` 每个 dll 的字节哈希、清单原文、契约指纹、加载器版本、宿主版本、编译器版本一起算出来的哈希，任一段变了自动未命中。同一 id 只留最新一份产物，`Temp/.cache/` 整个删掉也安全。

## 八、边界 {#p-ops-8}

- ZXMS 不走 AOT 发布，发布形态是三件套：单文件 exe、exe 旁的 `ZincXManagerShared.dll`、exe 旁 `lib\` 里的一批 dll。发布与装载细节见 [架构 · 服务端插件系统](../zxms/05-plugins.md)。
- `lib/` 里与宿主同名的 dll 不生效：`ZincXManagerServer`、`ZincXManagerOServer`、`ZincXManagerClient`、`ZincXManagerChat`、`ZincXManagerTests`、`ZincXManagerLockProbe`、`ZincXManagerLicTool`、`ZincXManagerShared`、旧契约名 `ZincXManager.PluginApi`（只为挡旧包，新插件不要再用）。`ZincXManagerShared` 的内部访问只开放给 7 个友元程序集：`ZincXManagerServer`、`ZincXManagerClient`、`ZincXManagerChat`、`ZincXManagerTests`、`ZincXManagerLockProbe`、`ZincXManagerOServer`、`ZincXManagerLicTool`。上面列表把 7 个都挡住，插件不能借 `lib/` 里的同名 dll 拿到 Shared 的内部访问权限。
- 包内 `lib/` 出现同名 dll 多份时，按文件名先登记者胜。

<!-- generated from docs-internal/plugins/OPS.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
