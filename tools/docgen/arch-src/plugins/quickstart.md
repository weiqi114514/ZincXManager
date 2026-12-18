---
title: 快速上手
description: 两个文件跑起第一个插件：装进 Plugin、敲 plugins、改一行再看效果。
---

# 第一个插件

> 你只写源码，宿主负责编译、加载与调用。这一页从一个空目录走到控制台里出现「运行中」。
> 字段逐个解释见 [MANIFEST.md](manifest)，写代码的细节见 [AUTHOR.md](author)，插件放哪、怎么开关见 [OPS.md](ops)。

## 一、建两个文件 {#p-quickstart-1}

目录形态如下；zip 形态把整个目录压成 `hello.zip`，`plugin.json` 仍在最外层：

```text
Plugin/hello/
├─ plugin.json
└─ src/HelloPlugin.cs
```

`plugin.json` 全文（UTF-8 无 BOM）：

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

`src/HelloPlugin.cs` 全文：

```csharp
using ZincXManager.PluginApi; // 提供 IZxmPlugin、IPluginContext、IPluginService

namespace HelloApp;

public sealed class HelloPlugin : IZxmPlugin
{
    public IPluginService? Enter(IPluginContext ctx)
    {
        ctx.Log("hello world");
        return null; // 本插件不对外提供服务
    }

    public void Exit()
    {
    }
}
```

三处容易写错：`plugin.json` 必须在包根、不能套一层目录；两个文件都存成 UTF-8 无 BOM；`files[].path` 要指到真的存在的 `.cs`。

## 二、装进去 {#p-quickstart-2}

1. 把 `hello` 整个目录放进 ZXMS 进程目录下的 `Plugin/`，与可执行文件同级。`Plugin/` 与 `Data/Plugin/` 启动时自动创建，没有就新建。
2. 启动 ZXMS。
3. 控制台敲 `plugins`。

## 三、应该看到什么 {#p-quickstart-3}

控制台输出 `plugins` 后看到：

```
[plugin] hello 1.0.0 运行中
```

主日志 `logs\MLog\ZXMS<yyyy-MM-dd_HH-mm-ss>.log` 里有插件目录的登记行：

```
[plugin] 插件目录：<ZXMS 目录>/Plugin
```

插件自己写的日志在插件日志 `logs\plg\hello\hello-<yyyy-MM-dd_HH-mm-ss>.log`，同时照常回显到控制台：

```
[Info] [03:25:35] [PluginHost/Main] [hello] hello world
```

行首依次是等级、时分秒、调用方类名/线程、`[hello]` 标签。类名取调用方源文件名：`ctx.Log` 经宿主 `PluginHost.cs` 写出，所以显示 `PluginHost`；改用 `ctx.Logger.Info`（在 `HelloPlugin.cs` 里调用）则显示 `HelloPlugin`。线程有名字显示名字（主线程为 `Main`），没有名字显示 `T` 加托管线程 ID。退出 ZXMS 时 `[hello] 已退出并卸载` 写进同一份插件日志，不进主日志。

## 四、改一行再看效果 {#p-quickstart-4}

1. 把 `ctx.Log("hello world")` 改成 `ctx.Log("hello again")`。
2. 控制台敲 `reload hello`。
3. 插件日志出现 `[hello] hello again`，旧实例被卸载；同一插件 id 的所有日志都在同一份 `logs\plg\hello\hello-<时间>.log` 里。

`reload <id>`（如上面的 `reload hello`）要求清单里 `hotReload` 为 `true`；写成 `false` 的插件敲 `reload hello` 会被拒；改完这类插件要重启 ZXMS。裸 `reload` 全量重扫时也逐个检查 `hotReload`：为 `true` 的正常重载，为 `false` 的跳过不重载并输出一条 info，已运行的实例保持运行。

## 五、没出现「运行中」先看这三处 {#p-quickstart-5}

1. `plugins` 那行状态：带码就看码，`-` 表示连清单都没过。
2. `plugins errors`：最近 20 条失败记录，带文件名、行号、源码行。
3. 主日志里搜 `[plugin] hello` 与 `[plugin:hello]`；插件自己打的日志去 `logs\plg\hello\` 下找。

三个最常见的码：`E101` 清单不在包根或文本带 BOM、`E102` 清单字段写错、`E130` 源码编译不过。全部错误码见 [CONTRACT.md](contract) 的错误码表。

## 六、下一步 {#p-quickstart-6}

- 想让别的插件调用你：看 [AUTHOR.md](author) 的「对外提供服务」。
- 想依赖别的插件：看「依赖别的插件」。
- 想要一份配置文件、一块数据目录和插件日志：看「配置与数据」与「日志：PluginLog」。

<!-- generated from docs-internal/plugins/QUICKSTART.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
