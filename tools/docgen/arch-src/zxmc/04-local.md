# 第 4 章 本机这一份

这一章说清客户端在本机写了哪些文件、老配置怎么补、日志放哪、单实例怎么绕过、设备身份怎么采集。

## 4.1 配置文件 {#s-4-1}

配置文件只有一个：`config.ini`，与主程序同目录。

路径在 `ZincXManagerClient\ClientConfig.cs:93`。取的是 `AppContext.BaseDirectory`，随程序走。

格式是一行一个键，键名小写，值后接 `&` 加中文名。`ClientConfig.cs:25` 起是键表。

| 分组 | 键 | 用途 |
| --- | --- | --- |
| 数据源 | `mode`、`czip`、`czport`、`ozip`、`ozport` | 连谁、连哪个端口 |
| 会话 | `user`、`userid`、`level`、`fullid` | 上次登录的账号 |
| 便捷登录 | `remember`、`savepassword`、`lasthash`、`lastlogin` | 记住账号与免登录 |
| 外观 | `theme`、`glass`、`alpha`、`wallpaper` | 配色、亚克力、透明度、壁纸 |
| 启动 | `oobe`、`oobestep`、`skipauth`、`startpage`、`startsection` | 首启引导与起始页 |
| 模块 | `modules` | 上次拿到的模块名单 |
| 更新 | `update.mode`、`update.mirror`、`updatecheck.version` | 更新方式与镜像 |
| 版本 | `configver` | 配置结构版本 |

其余键见 `ZincXManagerClient\ClientConfig.cs:25` 的 `Specs`：`mcserver`、`msgdays`、`msgcats`、`update.mirrors`、`update.relaunch`、`update.speed.*`。

取值约束写在中文名后面：整数写 `%1~65535`，0 与 1 写 `%0~1`，浮点加 `/f`。

缺键时 `Get` 自动写入缺省值，见 `ClientConfig.cs:105`。所以「没配过」与「配过」要看 `GetOrEmpty`。

`configver` 由迁移写，不要手改。写小了会重跑迁移，写大了会跳过后续迁移。

数据源那一组只在连接成功时回写。回写规则在 `ZincXManagerClient\ViewModels\ConnectViewModel.cs:444`。

## 4.2 配置迁移 {#s-4-2}

迁移在界面画出来之前跑一次，入口是 `ZincXManagerClient\Program.cs:41`。

代码在 `ZincXManagerClient\Services\ConfigMigrator.cs`。判断依据是 `configver` 这个键。

| 情况 | 行为 |
| --- | --- |
| 缺 `configver` | 当成版本 1 |
| 已等于当前版本 | 直接返回，不写盘 |
| 小于当前版本 | 先备份，再补齐 |

当前版本是 3，见 `ConfigMigrator.cs:25`。判断在 `:39`，跳过在 `:41`。

备份文件名为 `config.ini.bak-yyyyMMddHHmmss`，与配置同目录。备份按字节核对，核对不过就中止迁移，见 `:68`。

迁移做两件事：补齐缺键与中文名，补上镜像地址 `sixyin`。见 `:117`。

日志里会留一行「配置已从版本 X 迁移到 3」，见 `:60`。查不到这行说明没迁移。

迁移不删旧键。旧键留着不读，删掉反而无法对照旧版本现场。

## 4.3 日志 {#s-4-3}

日志是客户端唯一的线索，因为客户端没有控制台。

路径规则：程序目录下 `logs\ZXMCyyyy-MM-dd_HH-mm-ss.log`。见 `ZincXManagerShared\Logging\Logger.cs:110`。

| 优先级 | 来源 |
| --- | --- |
| 1 | 调用方显式传的目录 |
| 2 | `Logger.LogDirectory` |
| 3 | 环境变量 `ZXM_LOG_DIR` |
| 4 | 程序目录下 `logs` |

解析顺序在 `Logger.cs:84`。相对路径一律按程序目录算，见 `:102`。

等级六个：Debug、Trace、Info、Warning、Error、Fatal。文件里 `Warning` 写作 `Warn`。

等级表在 `ZincXManagerShared\Logging\LogLevel.cs`。低于设置等级的日志直接丢，见 `Logger.cs:131`。

日志不许写密码与令牌。两条具体规矩：

- 密码只传哈希，明文从不进日志。
- `510` 负载含令牌，出问题时只打段数，不打原文。见 `ZincXManagerClient\Chat\ChatBridge.cs:42`。

界面上的「日志」页读的是内存缓冲，不是文件。缓冲在 `ZincXManagerClient\Logging\LiveLog.cs`，启动时挂上，见 `Program.cs:69`。

`Program.cs:33` 把主线程命名为 `Main`。日志里才有 `[Program/Main]` 这样的标签。

## 4.4 单实例 {#s-4-4}

同一台机器只许开一个客户端。第二个实例直接退出。

互斥体名字是 `Local\ZincXManagerClient.SingleInstance`，见 `ZincXManagerClient\App.axaml.cs:25`。

第二个实例退出时留一行日志「已有一个客户端在运行,本次启动退出(单实例互斥)」，见 `:51`。

上一个实例被强杀时互斥体会被遗弃。代码把这种异常当成拿到互斥体，否则强杀一次就再也起不来。见 `:43`。

调试与测试要同时开多个客户端，设环境变量 `ZXM_NO_SINGLE_INSTANCE=1` 即可。判断在 `:33`。

| 场景 | 该不该绕过 |
| --- | --- |
| 正常使用 | 不绕过 |
| 同机对比两个账号 | 绕过 |
| 自动化测试 | 绕过 |

## 4.5 设备身份采集 {#s-4-5}

客户端在登录、注册、重登的负载末尾追加 `zxdi=1;…` 设备身份信封。采集代码在 `ZincXManagerShared\Account\DeviceIdentity.cs`，云实例 ID 探测在 `ZincXManagerShared\Account\CloudInstanceId.cs`。信封格式与服务端怎么选见 [ZXMS 第 3 章 3.8](../zxms/03-protocol.md#s-3-8)。

### 五个来源

| 来源 | 名称 | 本机读什么 | 上传的哈希输入 |
| --- | --- | --- | --- |
| 1 | 主板序列号 | Windows 读 SMBIOS Type 2 偏移 `0x07`；Linux 读 `/sys/class/dmi/id/board_serial`，读不到退 `product_serial`；macOS 用 ioreg 读 `IOPlatformSerialNumber` | 原始序列号的 SHA-256，纯 64 位小写十六进制，不加域前缀（沿用旧机器码算法，`MachineCode.cs`） |
| 2 | 已验证云实例 ID | 云厂商链路本地元数据端点，见下表 | `ZincXManager.DeviceIdentity/v1/2/` 加规范化实例 ID |
| 3 | 系统 UUID | Windows 读 SMBIOS Type 1 的 UUID；Linux 读 `/sys/class/dmi/id/product_uuid`；macOS 用 ioreg 读 `IOPlatformUUID` | `ZincXManager.DeviceIdentity/v1/3/` 加规范化 UUID |
| 4 | 操作系统安装 ID | Windows 读注册表 `HKLM\SOFTWARE\Microsoft\Cryptography` 的 `MachineGuid`；Linux 读 `/etc/machine-id`，读不到退 `/var/lib/dbus/machine-id` | `ZincXManager.DeviceIdentity/v1/4/` 加规范化安装 ID |
| 5 | 应用持久随机 GUID | `%LOCALAPPDATA%\ZincXManager\device.id`；缺失或损坏时生成新 GUID 落盘 | `ZincXManager.DeviceIdentity/v1/5/` 加规范化 GUID |

来源 2~5 的哈希是 SHA-256 取小写十六进制，输入为常量前缀 `ZincXManager.DeviceIdentity/v1/`、来源号、`/` 与规范化原值拼接（`DeviceIdentity.cs:77`、`:376-377`）。

原始标识只在本机参与哈希，不上传，不保存。来源 1 取不到主板序列号时，旧机器码字段写空串，信封不含来源 1。

来源 2~5 的哈希在服务端落成 token 时形如 `zxid:v1:<来源>:<哈希>`；来源 1 仍是纯哈希（`DeviceIdentity.cs:259-265`）。

### 云实例 ID 探测

- 只访问云厂商链路本地元数据端点，不走系统代理，不跟随重定向（`CloudInstanceId.cs:64-82`）。
- 单次请求超时 500 毫秒，连接超时 350 毫秒；整个探测总预算 1600 毫秒，到点取消在途请求（`CloudInstanceId.cs:69-82`、`:122-123`、`:147-170`）。
- 依次尝试阿里云、腾讯云、华为云 / OpenStack、AWS、Azure、Google Cloud，拿到一个通过校验的实例 ID 就停（`CloudInstanceId.cs:146-170`、`:173-185`）。
- 单个厂商失败、超时或响应格式不符只跳过，不抛异常。

| 云厂商 | 请求 | 请求头 | 响应校验 |
| --- | --- | --- | --- |
| 阿里云 ECS | `GET http://100.100.100.200/latest/meta-data/instance-id` | 无 | 状态 200；以 `i-` 开头，长度 6~64，其后为 ASCII 字母数字或 `-` |
| 腾讯云 CVM | `GET http://169.254.0.23/latest/meta-data/instance-id` | 无 | 状态 200；以 `ins-` 开头，长度 8~64，其后为 ASCII 字母数字 |
| 华为云 / OpenStack | `GET http://169.254.169.254/openstack/latest/meta_data.json` | 无 | 状态 200；取 `uuid`；`uuid` 缺失或不是有效 GUID 时继续试 `instance_id`；须为非空 GUID |
| AWS EC2 IMDSv2 | 先 `PUT http://169.254.169.254/latest/api/token`，再 `GET http://169.254.169.254/latest/meta-data/instance-id` | 第一步 `X-aws-ec2-metadata-token-ttl-seconds: 21600`；第二步 `X-aws-ec2-metadata-token: <令牌>` | 令牌长度 16~4096；实例 ID 以 `i-` 开头，长度 10~34，其后为十六进制字符 |
| Azure VM | `GET http://169.254.169.254/metadata/instance/compute/vmId?api-version=2021-02-01&format=text` | `Metadata: true` | 状态 200；正文为非空 GUID |
| Google Cloud | `GET http://169.254.169.254/computeMetadata/v1/instance/id` | `Metadata-Flavor: Google` | 状态 200；响应头 `Metadata-Flavor` 为 `Google`（不区分大小写）；正文纯数字，长度 1~32 |

各厂商的端点、头与校验在 `CloudInstanceId.cs:187-320`。华为云 / OpenStack 与 Azure 的 GUID 规范化为 `D` 形式；GUID 为全零视为无效。

### 采集时机与缓存

- 只在需要发送登录、注册、重登负载时采集。`LoginViewModel`、`OobeViewModel`、`ConnectViewModel` 在非 OOS 模式下调用 `DeviceIdentity.AppendToPayloadAsync`。
- `GetLoginEnvelopeAsync` 用 `Task.Run` 把硬件读取与云探测放到后台线程；结果在进程内缓存，之后的调用直接复用（`DeviceIdentity.cs:318-344`）。
- 第一次采集在后台线程执行，不阻塞 UI 线程。同一进程内再登录、注册、重登都用同一份信封。
- 断线自动重登也走同一份缓存信封，不重新采集。
- 单个来源采集失败只记一条警告 `[DeviceIdentity] 来源 N(名称) 不可用: …` 并跳过该来源，整次采集不抛异常（`DeviceIdentity.cs:272-316`、`:379-380`）。
- 客户端不读 `machine.trust`。本机可用的来源全部放进信封，用哪个由服务端按配置决定。

### 本机文件与传输范围

- 来源 5 的随机 GUID 存在 `%LOCALAPPDATA%\ZincXManager\device.id`（`Environment.SpecialFolder.LocalApplicationData` 下的 `ZincXManager\device.id`）。文件里是 36 字节的规范 GUID 文本；缺失或损坏时生成新 GUID 并落盘（`DeviceIdentity.cs:487-525`）。
- 信封只附加给所连的（子）服务端 ZXMS。OOS 直连 ZXMOS 时负载保持旧格式，不附加信封。
- 只有 ZXMS 读取信封。ZXMS 转发给 ZXMOS 前剥掉它，见 [ZXMS 第 3 章 3.8](../zxms/03-protocol.md#s-3-8)。

安全边界：哈希与机器码都由客户端自行上报，可被改过的客户端伪造或省略。它只用于普通设备识别、封禁与名额，不是密码学身份认证。

构建产物与版本号见 [第 5 章](./05-build.md#s-5-1)。连不上服务端先查 [第 6 章 6.2](./06-appendix.md#s-6-2)。

<!-- generated from tools/docgen/arch/zxmc/04-local.md；手改无效，重跑 prep_arch_md.py 覆盖 -->
