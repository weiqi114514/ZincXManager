# 客户端使用

<!-- 本页为手写源，生成器跳过（prep_arch_md.py 对 guide 组直接 continue），清空重建 arch-src 时务必保留。 -->

这一篇讲客户端窗口里有什么、每块做什么、设置项怎么用。

## 登录页

启动后先到登录页：

1. 填账号和密码。
2. 可勾「记住账号」「记住密码」，下次自动填（`ClientConfig.cs` 的 `remember` / `savepassword`）。
3. 管理账号勾「登录管理账号」，登录后按管理端布局显示。

登录走的是已连接的数据源：`SAOS` / `OS` 连 ZXMS，`OOS` 连 ZXMOS（`App.axaml.cs:194`）。

## 主界面与左侧导航

左侧竖排是分区导航，顺序固定（`ModuleRegistry.cs:20-32`）：

| 分区 | 内容 |
| --- | --- |
| 经济 | 商店、银行 |
| 社区 | 服务器广场、锌源广场 |
| 组织 | 个人组织、团队组织、企业组织 |
| 好友 | 好友列表、申请、私聊 |
| 小功能组 | 绑定 / 解绑 |
| 管理 | 版本管理、数据源管理、服务器管理、数据统计 |
| 设置 | 设置页 |
| 服务器管理 | RCON/ZXMM 桥接控制台、监听服务器、文件管理、mod/插件管理（仅管理账号） |
| 功能 | 管理功能入口（仅管理账号） |
| ZXM 管理 | ZXM 相关管理（仅管理账号） |
| 查询统计 | 查询与统计（仅管理账号） |

普通玩家看到前六个分区加设置；管理账号看到管理端四类（`ModuleRegistry.cs:114-121`）。分区里的卡片全被关掉时，该分区入口也会隐藏（`ModuleRegistry.cs` 的 `IsNavVisible`）。

侧栏有两种样式（`UiStyleManager.cs`）：经典（默认）236px，显示图标与文字；简洁 65px，只留图标导航与头像，隐藏文字，红点贴在图标右上，Logo 只保留图形，顺时针旋转 90°、缩放 0.9×，按可见墨迹在侧栏内水平居中（经典 Logo 保持左对齐）。消息展开态面板宽度随当前侧栏宽自适应：根网格宽减侧栏宽再减 20，最小 320；空态提示文字不变。切换样式立即生效，重启保持。

## 消息面板

消息是卡片，五种类型（`MessageCard.cs:27-33`）：

| 类型 | 用途 |
| --- | --- |
| `text` | 纯文本通知 |
| `update` | 版本更新提示 |
| `choice` | 二选一或多选一，带按钮 |
| `input` | 要求填一段文字 |
| `select` | 从列表里选一项 |

卡片固定 7 段字段，正文上限 500 字（`MessageCard.cs:21-24`）。卡片上有「确认」按钮，发出方需要的回答就从这里回（`MainWindow.axaml:620`）；不需要保留的卡片点「删除」（`MainWindow.axaml:586`）。

服务端公告的来源显示为 `ZXMS-<本服名称>`，方便区分是哪个服发的。

## 各分区怎么用

**经济**：商店买、银行存取，都走本服账目。

**社区**：服务器广场列出可进入的服务器；锌源广场是跨服展示面。

**组织**：个人、团队、企业三级；加入或创建后卡片里能看到成员与权限。

**好友**：好友列表、待处理申请、私聊窗口（`FriendsWindow.axaml`、`AddFriendWindow.axaml`、`ChatWindow.axaml`）。

**小功能组 → 绑定 / 解绑**：用 6 位绑定码把当前账号绑到 MC 玩家名（`MainWindow.axaml:755-797`）。绑定后进服才认得出是你；解绑随时可做。

**管理 → 服务器管理**：选本服列表里的 MC 服，切服、看状态。

## 首次启动向导（OOBE）

OOBE 的 SAOS / OS 共 10 步，OOS 共 8 步（`OobeViewModel.cs:26-28`）。

个性化新增「主界面样式」步骤，位于「透明样式」之后（零基 Step=3）：标题居中「请选择你想要的侧边栏样式」，下方两张 220×130 简笔缩略图，图下小字「经典」「简洁」，选中框用 ThemePrimary；右下角是「上一步」「下一步」。SAOS / OS / OOS 的连接方式选择也用同一个 `SegmentedChoice` 控件，分段按钮为直角。完成 OOBE 后主界面取所选样式。

## 设置页

「设置」分成这几块（`SettingsView.axaml:157-446`）：

- **数据源连接**：当前数据源、地址、官方数据源与地址；改完点连接。
- **背景壁纸**：支持 png / jpg / bmp。
- **透明样式与不透明度**：亚克力模糊开关，不透明度 0–100。
- **主界面样式**：直角分段控件的「经典」「简洁」两项，位于不透明度之后、配色之前，无帮助文字；切换立即生效（`UiStyleManager.cs`）。
- **配色**：内置几套主题，切换后全局生效（`ThemeOption.cs:55-97`）。
- **消息窗口**：自定义网页页签的页签名称与网页地址。
- **账号**：清掉本机记住的账号密码；退出登录并清除免登录记录。
- **消息保留**：本地消息保留天数 1–3650。
- **更新**：下载镜像清单；测速换源四项（速度下限、判定等待、复检间隔、连接超时）。
- **关于**：作者、链接、运行环境、文件位置。
- **下载**：当前版本与检查更新。

## 更新

启动时会检查更新，行为由 `update.mode` 决定（`ClientConfig.cs:68`）：

- `prompt`：有新版弹提示，默认。
- `off`：不检查，启动时跳过（`MainWindow.axaml.cs:1417`）。

更新包从镜像清单里选；开启测速后按速度自动换源。

## 配置文件

客户端配置在程序目录的 `config.ini`（`ClientConfig.cs:94`）。键名与含义直接看 `ClientConfig.cs` 的表：连接地址 `czip` / `czport`、官方端 `ozip` / `ozport`、界面 `theme` / `glass` / `alpha` / `wallpaper` / `uistyle`、更新 `update.*`。手改前先退出客户端，否则退出时会把内存值写回去。

`uistyle` 取 `classic`（经典，默认）或 `compact`（简洁）；缺失、空值或非法值按 `classic` 处理并写回 `classic`，重启后保持所选值（`UiStyleManager.cs`）。

## 常见问题

**界面显示「该页面还没做」**
该分区还没接功能，属正常占位。

**消息列表是空的**
先确认已连上数据源；再看 `msgcats` 是否把这类消息屏蔽了。

**改了壁纸没生效**
退出客户端再改 `config.ini`，或在设置页里改完点保存。

**更新一直失败**
设置 → 更新里换一个镜像，或把测速换源打开重试。

## 依据

- 分区顺序与标题：`ZincXManagerClient/Modules/ModuleRegistry.cs:20-32`、`ZincXManagerShared/Modules/ModuleCatalog.cs:35-45`
- 导航可见性规则：`ZincXManagerClient/Modules/ModuleRegistry.cs:114-121`、`IsNavVisible`
- 卡片标题：`ZincXManagerShared/Modules/ModuleCatalog.cs:48-73`
- 消息卡类型与上限：`ZincXManagerShared/Network/MessageCard.cs:21-33`
- 消息卡按钮：`ZincXManagerClient/Views/MainWindow.axaml:586`、`:620`
- 绑定窗口：`ZincXManagerClient/Views/MainWindow.axaml:755-797`
- 设置页分区：`ZincXManagerClient/Views/SettingsView.axaml:157-446`
- 更新开关：`ZincXManagerClient/ClientConfig.cs:68`、`SettingsViewModel.cs:441`、`MainWindow.axaml.cs:1417`
- 客户端配置路径：`ZincXManagerClient/ClientConfig.cs:94`
- 主界面样式：`ZincXManagerClient/UiStyleManager.cs`、`ZincXManagerClient/Views/MainWindow.axaml.cs:1334-1346`
- 设置项「主界面样式」：`ZincXManagerClient/Views/SettingsView.axaml:231-235`
- OOBE 主界面样式步骤：`ZincXManagerClient/Views/OobeWindow.axaml:261-315`、`:341`
- OOBE 步数：`ZincXManagerClient/ViewModels/OobeViewModel.cs:26-28`、`:58`
- `uistyle` 配置规格：`ZincXManagerClient/ClientConfig.cs:53`
