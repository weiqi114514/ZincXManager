---
title: plugin.json 字段说明
description: 九个字段逐个说明：能不能省、填什么、填错会怎样。
---

# plugin.json 字段说明

> `plugin.json` 是插件的清单。宿主先读它，再决定这个包能不能加载、按什么顺序加载、编译哪些文件。
> 只想先跑起来看 [QUICKSTART.md](quickstart)；写源码看 [AUTHOR.md](author)。

## 一、最小可用清单 {#p-manifest-1}

九个字段全给，可直接当新插件的起点：

```json
{
  "name": "你好插件",
  "id": "hello",
  "version": "1.0.0",
  "description": "最小示例：进入时写一行日志。",
  "zxm": ">=0.5.0",
  "loader": [1],
  "hotReload": true,
  "requires": [],
  "files": [
    { "path": "src/HelloPlugin.cs", "desc": "入口类" }
  ]
}
```

三条硬规矩：文件放在包的最外层，不许再套一层目录；存成 UTF-8 无 BOM；JSON 严格解析，不收尾逗号、不收注释。

## 二、字段总表 {#p-manifest-2}

九个字段，多一个就拒收。

| 字段名 | 类型 | 必填 | 说明 | 填写格式 |
|---|---|---|---|---|
| `name` | string | 是 | 插件名称 | 1~40 字；显示在 `plugins info` 第一行 `名称（id）` 的括号前；可以重名，重名靠 `id` 区分 |
| `id` | string | 是 | 插件ID | 不可重复、唯一；2~32 字符，只能 a-z 小写字母、数字、下划线，且以字母开头（`^[a-z][a-z0-9_]{1,31}$`）；包内导出命名空间的第一段必须与它相同，比对忽略大小写（`Demo_Plugin` 与 `demo_plugin` 视为同一个） |
| `version` | string | 是 | 插件版本号 | 三段半角整数（如 `1.0.0`）；别人 `requires` 比的就是它 |
| `description` | string | 是 | 插件简介 | 不超过 500 字，可以写空串；显示在 `plugins info` 的「简介」行，空串显示 `无` |
| `zxm` | string | 是 | 要求的宿主版本范围 | 只认 `0.5.0`、`>=0.5.0`、`>=0.5.0 <1.0.0` 三种写法；当前宿主 `0.6.0`，不在范围里就拒 |
| `loader` | int[] | 是 | 插件加载器支持版本列表 | 现在只有第 1 代。判定是「数组里包含 1 就放行」：`[1]`、`[1,2]`、`[2,1]` 都能装；不含 1（`[]`、`[2]`）报 `E104 loader 只支持 1，清单写的是：X` |
| `hotReload` | bool | 否 | 是否运行热重载 | 控制 `reload`、`reload <id>` 与 `plugins enable`；缺省 `false`；不影响 `plugins disable` |
| `requires` | object[] | 否 | 依赖的前置插件列表 | 每项两个键都必填；没有前置写 `[]` |
| `files` | object[] | 是 | 参与编译的源文件 | 至少 1 项，每项 `{path, desc}`；`path` 相对包根写，只认 `.cs`：写 `.dll` 报 `E144`，写 `.json` 会被当 C# 源码编译、报 `E130` |

`name`、`id`、`version`、`description`、`zxm` 五项缺失时统一报「缺少必填字段：X」。

## 三、嵌套字段 {#p-manifest-3}

### requires[] 每一项

| 字段名 | 类型 | 必填 | 说明 | 填写格式 |
|---|---|---|---|---|
| `id` | string | 是 | 前置插件的 `id` | 必须在 `Plugin/` 里真的存在；缺了本插件被临时禁用 |
| `version` | string | 是 | 要求前置的版本范围 | 可接受写法与 `zxm` 相同（`1.0.0` / `>=1.0.0` / `>=1.0.0 <2.0.0`）；比的是前置清单里的 `version`，不是接口版本。写错语法不会报「写法不认识」，会按版本不符拒收：`E112 前置 X 版本 V，要求 R` —— 看到这句先查自己这行的写法 |

`id` 另外决定三处落点：插件包根目录 `Plugin/<id>/`、插件数据目录 `Data\Plugin\<id>`（`PluginData` 的 `Directory` 自动取此路径，作者不能改）、插件日志目录 `logs\plg\<id>\`。`id` 先满足清单格式校验（`PluginGate`：`^[a-z][a-z0-9_]{1,31}$`，不合法报 `E103`）；目录名合法性方面，静态方法（如 `PluginData.ReadText(pluginId, …)`）内部经 `private static` 的 `PluginData.ForPlugin` 校验，作者不能直接调；非法 id 时返回 `PathOutOfRange` 并在主日志记 Error `PathOutOfRange：插件 ID 不能用作目录名`；实例构造 `new PluginData(id)` / `new PluginLog(id)` 抛 `ArgumentException`。

只许这两个键。`version` 漏写报「requires 缺少必填字段：version」。

### files[] 每一项

| 字段名 | 类型 | 必填 | 说明 | 填写格式 |
|---|---|---|---|---|
| `path` | string | 是 | 源文件路径 | 相对包根写（如 `src/HelloPlugin.cs`），只认 `.cs`。写 `.json` 会被当 C# 源码编译、报 `E130` 指着 JSON 的语法错；写 `.dll` 报 `E144`（程序集走包内 `lib/` 通道）；写其它扩展名即使文件真在包里也报 `E101 清单里声明的 X 不在包内` |
| `desc` | string | 否 | 给人看的备注 | 不参与编译 |

只许这两个键。数组顺序就是编译顺序，至少 1 项。

## 四、六个容易写错的点 {#p-manifest-4}

1. `version` 只认半角数字。`\d` 在 .NET 里也匹配全角，`１.０.０` 能过正则，但版本比较逐段转整数时失败，所以一律写半角。
2. `zxm` 只认三种写法。`<=`、裸 `>`、`<`、`^`、`~`、`*` 一律不认；想跟着宿主升级写 `>=0.5.0`，锁死一代才写精确值。
3. `files[]` 只收 `.cs`。包里多放的 `.cs` 只要没在这份数组里声明就不会被编译；把 `notes.txt` 写进来会报 `E101 ... 不在包内`，可文件明明在包里——这时候先看扩展名。
4. `requires[].version` 比的是前置自己的 `version` 字段，不是包文件名，也不是历史遗留的接口世代号。语法写错时不会有一句「写法不认识」，只会看到 `E112`，别去翻前置的清单。
5. `hotReload` 不是文件监听。宿主没有文件监视器，改盘上的文件不会有反应；它是裸 `reload`、`reload <id>` 与 `plugins enable` 的放行条件。
6. `id` 别带结尾换行。`.NET` 的 `$` 允许末尾 `\n`，`abc\n` 能过格式检查，随后报 `E122 导出命名空间 abc 必须以插件 id 开头（abc␊）`——那个换行看不见，很难自己对上。

## 五、填错会看到什么 {#p-manifest-5}

清单层的拒收文案逐字如下，全部落在 `E102`（`zxm` 与 `loader` 的语义错是 `E104`）：

| 情形 | 报的原文 |
|---|---|
| 文件为空 | `plugin.json 是空的` |
| JSON 语法错 | `plugin.json 不是合法 JSON：语法错误或嵌套深度超过上限`（有行号时追加「（第 N 行）」） |
| 顶层不是对象 | `plugin.json 顶层必须是对象` |
| 多写了字段 | `不认识的字段：X` |
| 缺必填字段 | `缺少必填字段：X` |
| 字段类型不对 | `X 必须是字符串` |
| `name` 长度越界 | `name 长度必须在 1–40 字（当前 N 字）` |
| `description` 过长 | `description 长度不能超过 500 字（当前 N 字）` |
| `version` 不是三段 | `version 必须是三段整数：0.3.1（当前 X）` |
| `loader` 不是数组 | `loader 必须是数组` |
| `loader` 元素不是整数 | `loader 的元素必须是整数` |
| `hotReload` 类型错 | `hotReload 必须是 true 或 false` |
| `files` 不是数组 | `files 必须是数组` |
| `files` 元素不是对象 | `files 的元素必须是对象` |
| `files` 里多写键 | `files 里不认识的字段：X` |
| `files[].desc` 类型错 | `files[].desc 必须是字符串` |
| `files` 为空 | `files 至少要 1 项` |
| `requires` 不是数组 | `requires 必须是数组` |
| `requires` 元素不是对象 | `requires 的元素必须是对象` |
| `requires` 里多写键 | `requires 里不认识的字段：X` |
| `requires` 缺 `version` | `requires 缺少必填字段：version` |
| `zxm` 写法不认识 | `zxm 写法不认识（只支持 0.5.0 / >=0.5.0 / >=0.5.0 <1.0.0）：X` |
| 宿主版本不在范围里 | `需要 zxm X，当前 Y` |
| `loader` 里没有 1 | `loader 只支持 1，清单写的是：X` |

## 六、字段与错误码对照 {#p-manifest-6}

| 字段 | 可能触发的码 |
|---|---|
| `name`、`description` | `E102` |
| `id` | `E102`（类型错）、`E103`（格式不合 / 与内置模块撞名 / 同 id 多份）、`E122`（导出命名空间第一段不符） |
| `version` | `E102`；被别人依赖而版本不符时，码落在依赖方的 `E112` |
| `zxm`、`loader` | `E102`、`E104` |
| `hotReload` | `E102`；命令被拒只是一行提示，不走码 |
| `requires` | `E102`、`E110`、`E111`、`E112`、`E113`、`E114` |
| `files` | `E102`、`E101`（声明的路径不在包内）、`E144`、`E130` |

每个码的含义与改法见 [CONTRACT.md](contract) 的错误码表。

<!-- generated from docs-internal/plugins/MANIFEST.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
