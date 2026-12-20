using System;  // 基础类型 / 常用静态方法
using System.Linq;  // LINQ 查询
using System.Text;  // 文本编码与 StringBuilder
using System.Threading.Tasks;  // async / await 异步
using Avalonia;  // 界面框架入口
using Avalonia.Animation;  // 界面框架
using Avalonia.Animation.Easings;  // 界面框架
using Avalonia.Controls;  // 窗口与控件
using Avalonia.Controls.ApplicationLifetimes;  // 桌面生命周期:拿全部窗口,收掉关掉功能的窗口
using Avalonia.Controls.Shapes;  // 图形(线 / 矩形 / 路径)
using Avalonia.Styling;  // 样式与主题
using Avalonia.Input;  // 鼠标键盘输入
using Avalonia.Interactivity;  // 路由事件
using Avalonia.Media;  // 画刷 / 颜色 / 几何
using Avalonia.Input.Platform;  // ClipboardExtensions:IClipboard 没有 SetTextAsync 实例方法,要靠扩展
using ZincXManagerClient.Chat;  // ChatBridge:收 510 时登记聊天后端地址
using ZincXManagerClient.Models;  // 客户端自身
using ZincXManagerClient.Modules;  // 模块登记处 / 开关状态
using ZincXManagerClient.Navigation;  // ESC 返回 / 连击判定
using ZincXManagerClient.Services;  // 导入 UpdateService(启动查更新)
using ZincXManagerClient.ViewModels;  // 客户端自身
using ZincXManagerShared.Friend;  // FriendCodec / ChatLog:好友负载编解码与本地聊天记录
using ZincXManagerShared.Logging;  // 共享库
using ZincXManagerShared.Modules;  // 模块编号
using ZincXManagerShared.Network;  // 共享库

namespace ZincXManagerClient.Views;

public partial class MainWindow : Window
{
    /// <summary>主窗口的构造函数:挂心跳、拉伸、拖拽,恢复上次状态。</summary>
    public MainWindow()
    {
        InitializeComponent();

        // ESC 返回:KeyDown 冒泡(输入控件能先拿到),KeyUp / 按下用隧道事件兜底清连击与长按标记
        AddHandler(KeyDownEvent, OnMainKeyDown);
        AddHandler(KeyUpEvent, OnMainKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnAnyPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => ResetEscapeInput();

        // 回主界面时收起消息面板:DataContext 可能在构造后才赋上(对象初始化器),所以两处都挂
        DataContextChanged += (_, _) => AttachMessagesPanelVm();
        AttachMessagesPanelVm();

        Opened += (_, _) => ScrollDrag.AttachAll(this);

        // 左下角 ID 那行:右键「复制 ID」,把完整账号 ID 抄进剪贴板(别人拿它搜得到我)
        UserIdText.ContextMenu = BuildCopyIdMenu();

        // 启动后按设置查一次更新(不挡启动,失败只弹提示条)
        Opened += (_, _) => _ = CheckUpdateOnStartupAsync();

        // 小功能组:点条目 → 主窗口决定打开什么
        WidgetsPage.WidgetActivated += OnWidgetActivated;

        // 绑定码 6 格:填满一格自动跳下一格
        var codeBoxes = new[] { Code0, Code1, Code2, Code3, Code4, Code5 };
        for (var i = 0; i < codeBoxes.Length; i++)
        {
            var index = i;
            codeBoxes[i].PropertyChanged += (_, args) =>
            {
                if (args.Property != TextBox.TextProperty)
                {
                    return;
                }

                if (codeBoxes[index].Text is { Length: >= 1 } && index < codeBoxes.Length - 1)
                {
                    codeBoxes[index + 1].Focus();
                }
            };
        }

        // 绑定 / 解绑回执:关掉覆盖层并告诉用户结果
        BindAckArrived += (ok, detail) =>
        {
            BindOverlay.IsVisible = false;
            _ = ok ? MessageDialog.InfoAsync(this, "绑定成功", detail)
                   : MessageDialog.WarnAsync(this, "操作失败", detail);
        };
        // 右下角拖拽手柄:窗口没有系统边框,靠它拉大小
        ResizeGrip.PointerPressed += OnGripPressed;
        ResizeGrip.PointerMoved += OnGripMoved;
        ResizeGrip.PointerReleased += OnGripReleased;
        // 心跳:每 5 秒看一次连接还在不在;断了就用红色提示条告知并自动重连(最多 5 次)
        Opened += (_, _) => StartHeartbeat();
        Opened += (_, _) => RefreshFunctionPages();

        // 调试用:config 里写 testmsg=1 就塞两条消息(Markdown / HTML),看渲染效果
        Opened += (_, _) =>
        {
            if (ClientConfig.GetOrEmpty("testmsg") == "1")
            {
                Vm?.AddMessage(new Models.MessageItem
                {
                    Title = "Markdown 测试",
                    Body = "# 大标题\n## 小标题\n这是 **粗体** 和反引号代码的段落。\n- 列表项一\n- 列表项二",
                });
                Vm?.AddMessage(new Models.MessageItem
                {
                    Title = "HTML 测试",
                    Body = "<h2>HTML 标题</h2><p>带粗体和斜体的段落。</p><ul><li>第一项</li><li>第二项</li></ul>",
                });
            }
        };

        // 调试用:config 里写 testtoast=1 就弹一条长提示,看换行/高度对不对
        Opened += (_, _) =>
        {
            if (ClientConfig.GetOrEmpty("testtoast") == "1")
            {
                // 测试用:隔两秒弹一次,方便截图
                var left = 8;
                var timer = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(2) };
                timer.Tick += (_, _) =>
                {
                    Vm?.ShowToast("已确认对方是官方服务端:锌能源ZXMOS官方服务器(序列号 ZXM-2026-0002),欢迎回来", ToastKind.Success);
                    if (--left <= 0)
                    {
                        timer.Stop();
                    }
                };
                timer.Start();
            }
        };

        // 登录后才建立连接:前几秒每秒核对一次"官方社区"该不该显示(连上就显示,断开就收)
        Opened += (_, _) => StartOfficialWatch();

        // 模块开关一变:把功能已经关掉的那些窗口收起来(好友条 / 聊天窗 / 镜像窗等)
        Opened += (_, _) =>
        {
            CloseWindowsOfDisabledModules();
            ModuleState.Changed += CloseWindowsOfDisabledModules;
        };
        Closed += (_, _) => ModuleState.Changed -= CloseWindowsOfDisabledModules;

        // 窗口关掉就把视图模型从开关事件上摘下来:否则旧实例被静态事件钉住,重连后会有好几个在跑
        Closed += (_, _) => (Vm as IDisposable)?.Dispose();

        // 窗口材质只在这里定一次:运行中改 TransparencyLevelHint 会让 Windows 重建窗口,
        // 屏幕上会闪出"像多了一个窗口"的东西,所以开关只换材料、不动材质
        ThemeManager.ApplyWindowMaterial(this);

        Opened += (_, _) => ApplyMaterial(ThemeManager.GlassEnabled);
        ThemeManager.GlassChanged += ApplyMaterial;
        Closed += (_, _) => ThemeManager.GlassChanged -= ApplyMaterial;

        // 主界面样式(经典 / 简洁)在设置里一改就立刻套用;根网格列宽变了要等下一次布局完成才能量到新宽度
        UiStyleManager.Changed += ApplyUiStyle;
        Closed += (_, _) => UiStyleManager.Changed -= ApplyUiStyle;
        LayoutUpdated += OnMainLayoutUpdated;
        Closed += (_, _) => LayoutUpdated -= OnMainLayoutUpdated;
        ApplyUiStyle(null, EventArgs.Empty);

        // 服务端下发的消息(公告 500 / 定向推送 501)接到右侧消息面板
        Opened += (_, _) => AttachSession();
        Opened += (_, _) => Logging.LiveLog.Entries.CollectionChanged += OnLogsChanged;
        Closed += (_, _) => DetachSession();
        Closed += (_, _) => Logging.LiveLog.Entries.CollectionChanged -= OnLogsChanged;

        // 窗口关掉就停心跳:否则关了主界面还在后台重连,连不上又弹一个新窗口出来
        Closed += (_, _) =>
        {
            _heartbeat?.Stop();
            _heartbeat = null;
        };

        // 调试 / 自动化(和 skipauth / startpage 一个路子):config 里 testaction=customaddress
        // 就直接走一遍"改用第三方官方服务端"的流程,用来测 5 秒阅读确认
        Opened += async (_, _) =>
        {
            if (ClientConfig.GetOrEmpty("testaction") != "customaddress")
            {
                return;
            }

            await Task.Delay(800);
            Logger.Log(LogLevel.Info, "[ZXMC] testaction=customaddress:准备打开第三方官方服务端风险说明");
            await SettingsPage.OpenCustomAddressFlowAsync();
        };
    }

    /// <summary>左下角 ID 的右键菜单:选中行就能复制,不用去别处翻。</summary>
    private ContextMenu BuildCopyIdMenu()
    {
        var copy = new MenuItem { Header = "复制 ID" };
        copy.Click += async (_, _) => await CopyUserIdAsync();
        return new ContextMenu { Items = { copy } };
    }

    /// <summary>把当前账号的 ID 抄进剪贴板:复制完整ID(别人拿它搜得到我),不能再是左下角那个短码。</summary>
    private async Task CopyUserIdAsync()
    {
        // 左下角只显示最后的编号,完整值存在 ViewModel 里;它没有时才退到会话缓存
        var text = (Vm?.UserIdFull ?? "").Trim();
        if (text.Length == 0)
        {
            text = ClientSession.FullId.Trim();
        }

        if (text.Length == 0)
        {
            text = ClientSession.UserId.Trim();
        }

        if (text.Length == 0)
        {
            Vm?.ShowToast("还没登录,没有 ID 可复制", ToastKind.Warning);
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            Vm?.ShowToast("复制失败:这台机器上拿不到剪贴板", ToastKind.Warning);
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            Vm?.ShowToast("已复制 ID:" + text, ToastKind.Success);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 复制账号 ID 失败: " + ex.Message);
            Vm?.ShowToast("复制失败:" + ex.Message, ToastKind.Warning);
        }
    }

    /// <summary>挂上当前会话的收包事件(连接视图模型已经在 UI 线程回调,这里直接改界面)。</summary>
    private void AttachSession()
    {
        if (ClientSession.Connect is { } connect)
        {
            connect.PacketReceived += OnServerPacket;
            connect.OfficialChecked += OnOfficialChecked;
            connect.PropertyChanged += OnConnectChanged;
            connect.UpdateRequiredRaised += OnUpdateRequired;

            // 官方社区卡片按实际连接状态显示(直连 ZXMOS / 经子服连官方都算)
            Vm?.RefreshOfficialVisibility();
        }

        // 窗口开起来再要一次历史消息(5004 补发):这一刻收包事件才挂上,不然补发的包没人接。
        // 已经在登录成功时要过一次的,这里再要一次也不要紧 —— 客户端按「来源+消息号」去重,不会多出一条。
        if (Vm is { } vm)
        {
            _ = vm.RequestMessageHistoryAsync();

            // 进主界面先问一次好友申请(6056):6057 回来才知道「好友」那一行的红点亮不亮
            _ = vm.RequestFriendRequestsAsync();
        }
    }

    // ---------- 消息面板页签 ----------

    /// <summary>点页签:切到对应分类。</summary>
    private void OnTabClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is null || sender is not Button b || b.DataContext is not Models.MessageTab tab)
        {
            return;
        }

        var index = Vm.Tabs.IndexOf(tab);
        if (index < 0)
        {
            return;
        }

        Logger.Log(LogLevel.Info, $"[ZXMC] 切到页签:{tab.Label}(index={index})");
        Vm.SelectTab(index);

        AnimateUnderline(Vm.UnderlineOffset);
    }

    /// <summary>蓝色小条滑到目标位置(180ms);动画失败就直接跳位,不影响切换。</summary>
    private void AnimateUnderline(double to)
    {
        if (this.FindControl<Rectangle>("TabUnderline")?.RenderTransform is not TranslateTransform t)
        {
            return;
        }

        // 先把逻辑位置定下来:即使动画库出问题,小条也不会停在旧位置
        t.X = to;

        try
        {
            var animation = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        Setters =
                        {
                            new Setter { Property = TranslateTransform.XProperty, Value = to },
                        },
                    },
                },
            };

            _ = animation.RunAsync(t);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 页签小条动画失败(已直接跳位): " + ex.Message);
        }
    }

    /// <summary>清空日志面板(只清屏幕上的,不删日志文件)。</summary>
    private void OnClearLogClick(object? sender, RoutedEventArgs e) => Logging.LiveLog.Clear();

    /// <summary>新日志进来就滚到底部,保证"实时"看着不累。</summary>
    private void OnLogsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (IsVisible && LogScroll.IsVisible)
        {
            LogScroll.ScrollToEnd();
        }
    }

    /// <summary>刷新更新日志。</summary>
    private void OnRefreshChangelogClick(object? sender, RoutedEventArgs e) => Vm?.LoadChangelog();

    /// <summary>刷新网页。</summary>
    private void OnLoadWebClick(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null)
        {
            _ = Vm.LoadWebAsync();
        }
    }

    /// <summary>用系统默认浏览器打开自定义网页。</summary>
    private async void OnOpenWebClick(object? sender, RoutedEventArgs e)
    {
        var url = Vm?.WebUrl ?? "";
        if (url.Length == 0)
        {
            return;
        }

        // 有多个浏览器时让用户选(火狐 / Chrome / Edge / 360…),只有一个就直接用
        var browsers = Models.BrowserLauncher.List();

        try
        {
            if (browsers.Count > 1)
            {
                var names = browsers.Select(b => b.Name).ToArray();
                var picked = await MessageDialog.ChooseAsync(this, "用浏览器打开",
                    "想在哪个浏览器里看这个页面?", names, "打开", "选一个就行");

                if (picked is null)
                {
                    return;
                }

                var target = browsers.FirstOrDefault(b => b.Name == picked);
                if (target.Path is null)
                {
                    return;
                }

                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target.Path, url)
                {
                    UseShellExecute = true,
                });
                return;
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 打开网页失败: " + ex.Message);
        }
    }

    /// <summary>窗口关掉就退订,免得连接还活着却一直往已销毁的界面写。</summary>
    private void DetachSession()
    {
        if (ClientSession.Connect is { } connect)
        {
            connect.PacketReceived -= OnServerPacket;
            connect.OfficialChecked -= OnOfficialChecked;
            connect.UpdateRequiredRaised -= OnUpdateRequired;
        }

        // 好友窗是独立顶层窗,主窗关了它不会跟着关:留着它只会照常发 6050/6056 却再也收不到 6051/6062
        _friendsWindow?.Close();
        _friendsWindow = null;
    }

    /// <summary>官方验证第二层的结果:通过就轻描淡写提一句;不是官方服务端就明确警告(官方构建会直接断开)。</summary>
    private Avalonia.Threading.DispatcherTimer? _officialTimer;

    private void StartOfficialWatch()
    {
        _officialTimer?.Stop();
        var ticks = 0;
        _officialTimer = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(1) };
        _officialTimer.Tick += (_, _) =>
        {
            Vm?.RefreshOfficialVisibility();
            if (++ticks >= 10)
            {
                _officialTimer?.Stop();
            }
        };
        _officialTimer.Start();
    }

    /// <summary>连接状态变化后刷新。</summary>
    private void OnConnectChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectViewModel.IsConnected))
        {
            Vm?.RefreshOfficialVisibility();
        }
    }

    /// <summary>处理官方验证结果。</summary>
    private void OnOfficialChecked(bool ok, string detail)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        if (ok)
        {
            vm.ShowToast($"已确认对方是官方服务端:{detail}", ToastKind.Success);
            return;
        }

        vm.ShowToast("注意:对方不是官方服务端", ToastKind.Warning, 6000);
        Logger.Log(LogLevel.Warning, "[ZXMC] 官方验证提示:" + detail);
    }

    /// <summary>绑定/解绑回执:窗口在就订阅显示,没人订阅直接弹框</summary>
    public event Action<bool, string>? BindAckArrived;

    /// <summary>打开「选择 MC 服务器」弹窗:先拉列表(6070),选完切服(6072),清单由服务端连接表 <c>Data/ZXMMC.dat</c> 下发。</summary>
    public void OpenServerPicker()
    {
        _ = OpenServerPickerAsync();
    }

    /// <summary>打开 RCON / ZXMM 桥接控制台:切页,把配置里选中的服同步成目标服,再拉一次清单(6084)。</summary>
    public void OpenConsole()
    {
        if (Vm is not { } vm)
        {
            return;
        }

        vm.Console.PreferServer(ClientConfig.GetMcServer());
        vm.NavigateTo(NavigationRules.ConsolePage);
        Logger.Log(LogLevel.Info, "[控制台] 打开 RCON / ZXMM 桥接控制台,请求服务器清单(6084)");
        _ = vm.Console.RefreshServersAsync();
    }

    /// <summary>拉列表 → 弹窗 → 等用户选;弹窗关掉就把订阅拆了。</summary>
    private async Task OpenServerPickerAsync()
    {
        try
        {
            var connect = ClientSession.Connect;
            if (connect is null)
            {
                await MessageDialog.WarnAsync(this, "选择 MC 服务器", "还没连上服务端,稍后再试。");
                return;
            }

            var picker = new ServerPickWindow();

            //6071 走的是网络读线程,改界面必须回 UI 线程
            void OnList(string payload) => Avalonia.Threading.Dispatcher.UIThread.Post(
                () => picker.SetServers(ParseServerList(payload), ClientConfig.GetMcServer()));

            connect.ServerListReceived += OnList;
            picker.Applied += id => _ = ApplyServerAsync(picker, connect, id);
            picker.Closed += (_, _) => connect.ServerListReceived -= OnList;

            Logger.Log(LogLevel.Info, "[数据分离] 打开选服窗口,请求服务器列表(6070)");
            _ = connect.SendAsync(Protocol.ServerListReq, string.Empty);
            await picker.ShowDialog(this);
            Logger.Log(LogLevel.Info, "[数据分离] 选服窗口已关闭");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, "[数据分离] 选服窗口出错: " + ex);
            await MessageDialog.WarnAsync(this, "选择 MC 服务器", "打不开选服窗口:" + ex.Message);
        }
    }

    /// <summary>把 671 的负载解析成 (ID, 名称) 列表;坏行直接跳过,不让一行脏数据挡住整个列表。</summary>
    private static System.Collections.Generic.List<(int Id, string Name)> ParseServerList(string payload)
    {
        var list = new System.Collections.Generic.List<(int Id, string Name)>();
        foreach (var row in payload.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = row.Trim().Split('|');   //拆分结果
            if (parts.Length < 2 || !int.TryParse(parts[0].Trim(), out var id) || id <= 0)
            {
                continue;
            }

            list.Add((id, parts[1].Trim()));
        }

        return list;
    }

    /// <summary>
    /// 应用切服:写 mcserver → 「正在请求」→ 发 6072 → 「正在等待数据」→ 等 6073 →
    /// 「正在加载数据」→ 重新拉一次绑定关系 → 关框。任一步失败都回滚 mcserver。
    /// </summary>
    private async Task ApplyServerAsync(Window owner, ConnectViewModel connect, int serverId)
    {
        var progress = new ProgressDialog();
        var ack = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnAck(string payload) => ack.TrySetResult(payload);

        connect.ServerSwitchAck += OnAck;
        progress.SetText("正在请求");
        _ = progress.ShowDialog(owner);

        var previous = ClientConfig.GetMcServer();
        ClientConfig.SetMcServer(serverId);

        try
        {
            var sent = await connect.SendAsync(Protocol.ServerSwitchReq, serverId.ToString());
            if (!sent)
            {
                ClientConfig.SetMcServer(previous);
                progress.Finish();
                await MessageDialog.WarnAsync(owner, "切换服务器", "请求没发出去,还连着原来的服务器。");
                return;
            }

            progress.SetText("正在等待数据");
            var done = await Task.WhenAny(ack.Task, Task.Delay(5000));   // 服务端 5 秒不回就放弃
            if (done != ack.Task)
            {
                ClientConfig.SetMcServer(previous);
                progress.Finish();
                await MessageDialog.WarnAsync(owner, "切换服务器", "服务端 5 秒没有回应,请稍后再试。");
                return;
            }

            var reply = (await ack.Task).Trim();
            if (!reply.StartsWith("ok", StringComparison.OrdinalIgnoreCase))
            {
                ClientConfig.SetMcServer(previous);
                progress.Finish();
                await MessageDialog.WarnAsync(owner, "切换服务器",
                    reply.Length > 4 ? reply[4..].Trim() : "服务端拒绝了这次切换");
                return;
            }

            progress.SetText("正在加载数据");
            QueryBindAsync();                 // 切完重新拉一次绑定关系(6029),回来直接刷成那台服的数据
            await ReloadAfterServerSwitchAsync(serverId);   // 好友 / 申请 / 历史一起重拉,别留着上一台服的界面
            await Task.Delay(400);            // 让「正在加载数据」这一级看得见
            progress.Finish();
            Logger.Log(LogLevel.Info, $"[数据分离] 已切换到服务器 {serverId}");
        }
        catch (Exception ex)
        {
            ClientConfig.SetMcServer(previous);
            progress.Finish();
            Logger.Log(LogLevel.Warning, "[数据分离] 切服失败: " + ex.Message);
            await MessageDialog.WarnAsync(owner, "切换服务器", "切换失败:" + ex.Message);
        }
        finally
        {
            connect.ServerSwitchAck -= OnAck;
        }
    }

    /// <summary>问服务端:我这个账号绑了谁(6029,回 6030)。</summary>
    private async void QueryBindAsync()
    {
        var connect = ClientSession.Connect;
        if (connect is null)
        {
            return;
        }

        try
        {
            await connect.SendAsync(Protocol.BindQuery, string.Empty);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[绑定] 查询失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 切服成功后的重拉:好友列表(6050)/ 好友申请(6056)/ 历史消息(5005)。
    /// 切服本身已经成功,任一步失败只记 Warn,不回滚、不弹窗打断用户。
    /// </summary>
    /// <param name="serverId">刚切过去的服务器编号(只用于日志)。</param>
    private async Task ReloadAfterServerSwitchAsync(int serverId)
    {
        var connect = ClientSession.Connect;
        if (connect is null)
        {
            Logger.Log(LogLevel.Warning, "[数据分离] 切服后重拉跳过:连接不在了");
            return;
        }

        var ok = new System.Collections.Generic.List<string>();       //发成功的步骤,日志里好核对
        var failed = new System.Collections.Generic.List<string>();   //发失败的步骤

        async Task SendStepAsync(string name, Func<Task<bool>> send)
        {
            try
            {
                if (await send())
                {
                    ok.Add(name);
                    return;
                }

                failed.Add(name);
                Logger.Log(LogLevel.Warning, $"[数据分离] 切服后重拉 {name} 没发出去:连接已断开");
            }
            catch (Exception ex)
            {
                failed.Add(name);
                Logger.Log(LogLevel.Warning, $"[数据分离] 切服后重拉 {name} 失败: {ex.Message}");
            }
        }

        await SendStepAsync("好友列表(6050)", () => connect.SendAsync(Protocol.FriendListQuery, ""));
        await SendStepAsync("好友申请(6056)", () => connect.SendAsync(Protocol.FriendRequestsQuery, ""));

        // 历史消息走现有的补发入口(5005):它自己会判连接在不在
        if (Vm is { } vm && connect.IsConnected)
        {
            await SendStepAsync("历史消息(5005)", async () =>
            {
                await vm.RequestMessageHistoryAsync();
                return true;
            });
        }

        Logger.Log(LogLevel.Info,
            $"[数据分离] 切服 {serverId} 后重拉:{string.Join(" / ", ok)}" +
            (failed.Count > 0 ? $";失败 {string.Join(" / ", failed)}" : ""));
    }

    /// <summary>绑定二次确认:用户点了「确定绑定」才把令牌发回服务端(631)。</summary>
    private async Task ConfirmBindAsync(string token, string player)
    {
        var connect = ClientSession.Connect;
        if (connect is null || token.Length == 0)
        {
            return;
        }

        var agree = await MessageDialog.ConfirmAsync(this, "绑定确认",
            $"确定把当前账号绑定到 MC 玩家「{player}」吗？\n绑定后这名玩家进服时，需要你在登录请求上点同意。",
            yes: "确定绑定", no: "取消", hint: "绑定码是一次性的，确认后才会真正写入服务端");

        if (!agree)
        {
            Logger.Log(LogLevel.Info, "[绑定] 用户取消了绑定确认");
            return;
        }

        try
        {
            await connect.SendAsync(Protocol.BindConfirm, token);
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[绑定] 确认发送失败: " + ex.Message);
        }
    }

    /// <summary>收到登录请求(6021):弹窗问玩家,回答发回服务端(6022)。 绑定码窗口做好之前先用通用对话框顶着。</summary>
    /// <param name="requestId">请求 ID(622 要原样带回)。</param>
    /// <param name="player">要进服的 MC 玩家名。</param>
    /// <param name="ip">服务端看到的连接 IP(经隧道时可能是 127.0.0.1)。</param>
    /// <param name="geo">服务端按连接 IP 查好的归属地。</param>
    /// <param name="lanIp">ZXMC 上报的局域网地址(没有就是空串)。</param>
    private async Task HandleLoginAskAsync(string requestId, string player, string ip, string geo, string lanIp)
    {
        var connect = ClientSession.Connect;
        if (connect is null || requestId.Length == 0)
        {
            return;
        }

        // 专用弹窗(外观和 MessageDialog 一套):显示账号 / IP / 归属地,让玩家决定放不放行
        var dialog = new LoginRequestWindow(player, ip, geo, lanIp);
        await dialog.ShowDialog(this);
        var agree = dialog.Agreed;

        try
        {
            await connect.SendAsync(Protocol.LoginAnswer, $"{requestId}|{(agree ? "yes" : "no")}");
            Logger.Log(LogLevel.Info, $"[登录] 已回服务端:请求 {requestId} → {(agree ? "同意" : "拒绝")}");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Warning, "[登录] 回执发送失败: " + ex.Message);
        }
    }


    /// <summary>小功能组点了某个功能:绑定走覆盖层,好友开独立窗,其余先提示。</summary>
    private void OnWidgetActivated(string key)
    {
        switch (key)
        {
            case "bind":
                ShowBindOverlay();
                break;

            case "friends":
                ShowFriendsWindow();
                break;

            default:
                _ = MessageDialog.InfoAsync(this, "还没接", $"「{key}」这个功能还没接上,先把绑定/解绑做完。");
                break;
        }
    }

    /// <summary>打开绑定 / 解绑覆盖层(灰色遮罩 + 无边框面板),先显示两个大选项。</summary>
    private void ShowBindOverlay()
    {
        BindHeader.Text = "绑定 / 解绑";
        BindChoicePanel.IsVisible = true;
        BindInputPanel.IsVisible = false;
        UnbindPanel.IsVisible = false;
        BindHint.Text = "";
        foreach (var box in new[] { Code0, Code1, Code2, Code3, Code4, Code5 })
        {
            box.Text = "";
        }

        BindOverlay.IsVisible = true;

        // 顺手问一下服务端:这个账号现在绑了谁(解绑页要显示出来)
        QueryBindAsync();
    }

    /// <summary>关掉覆盖层。</summary>
    private void OnBindCloseClick(object? sender, RoutedEventArgs e)
    {
        BindOverlay.IsVisible = false;
    }

    /// <summary>选"绑定"或"解绑"。</summary>
    private void OnBindChoiceClick(object? sender, RoutedEventArgs e)
    {
        var tag = (sender as Button)?.Tag as string ?? "";
        BindChoicePanel.IsVisible = false;

        if (tag == "bind")
        {
            BindHeader.Text = "绑定";
            BindInputPanel.IsVisible = true;
            Code0.Focus();
        }
        else
        {
            BindHeader.Text = "解绑";
            UnbindPanel.IsVisible = true;
            // 列表在 ShowBindOverlay 里那次 6029 的 6030 回执里已经填好;这里不重复问一遍
            if (UnbindListPanel.Children.Count == 0)
            {
                UnbindInfo.Text = "正在查询…";
            }
        }
    }

    /// <summary>按 6030 的玩家名重建解绑列表:一个玩家一行,行尾一个解绑按钮。</summary>
    /// <param name="players">这个账号名下的玩家名(顺序按服务端给的)。</param>
    private void RebuildUnbindList(System.Collections.Generic.List<string> players)
    {
        UnbindListPanel.Children.Clear();

        if (players.Count == 0)
        {
            UnbindInfo.Text = "还没有绑定任何 MC 玩家。先让玩家进一次服,踢人提示里会给 6 位绑定码,填到「绑定」里即可。";
            return;
        }

        foreach (var player in players)
        {
            UnbindListPanel.Children.Add(BuildUnbindRow(player));
        }

        UnbindInfo.Text = players.Count == 1
            ? "当前账号绑定了 1 个玩家。"
            : $"当前账号绑定了 {players.Count} 个玩家,逐个解绑。";
    }

    /// <summary>解绑列表的一行:左边玩家名,右边一个红色「解绑」。</summary>
    private Control BuildUnbindRow(string player)
    {
        var name = new TextBlock
        {
            Text = player,
            FontSize = 13,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
        };

        var button = new Button
        {
            Content = "解绑",
            Height = 28,
            Padding = new Thickness(16, 0, 16, 0),
            CornerRadius = new CornerRadius(0),
            Background = Brush.Parse("#C62828"),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand),
        };
        button.Click += async (_, _) => await UnbindOneAsync(player);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
        };
        Grid.SetColumn(name, 0);
        Grid.SetColumn(button, 1);
        grid.Children.Add(name);
        grid.Children.Add(button);

        return new Border
        {
            Child = grid,
            Padding = new Thickness(12, 8, 10, 8),
            Background = Brush.Parse("#F2FFFFFF"),
            BorderBrush = new SolidColorBrush(Color.Parse("#DDE4E4")),
            BorderThickness = new Thickness(1),
        };
    }

    /// <summary>列表里点了某一个玩家的「解绑」:先确认,再发 6028(负载是玩家名)。</summary>
    private async Task UnbindOneAsync(string player)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        var agree = await MessageDialog.ConfirmAsync(this, "解绑确认",
            $"确定解除当前账号与 MC 玩家「{player}」的绑定吗？\n解绑后这名玩家再进服需要重新绑定，在线的会被踢下线。",
            yes: "确定解绑", no: "取消", hint: "账号本身不会受影响");

        if (!agree)
        {
            return;
        }

        UnbindInfo.Text = $"正在解绑「{player}」…";
        if (!await vm.SendUnbindAsync(player))
        {
            UnbindInfo.Text = "发送失败,检查连接";
        }
    }

    /// <summary>提交绑定码(6026)。</summary>
    private async void OnBindSubmitClick(object? sender, RoutedEventArgs e)
    {
        var code = string.Concat(Code0.Text, Code1.Text, Code2.Text, Code3.Text, Code4.Text, Code5.Text)
            .Trim().ToUpperInvariant();

        if (code.Length != 6)
        {
            BindHint.Text = "6 位都要填满";
            return;
        }

        if (Vm is not { } vm)
        {
            BindHint.Text = "界面还没准备好";
            return;
        }

        BindHint.Text = "正在提交…";
        BindHint.Foreground = Avalonia.Media.Brush.Parse("#4A6B78");
        if (!await vm.SendBindAsync(code))
        {
            BindHint.Text = "发送失败,检查连接";
            BindHint.Foreground = Avalonia.Media.Brush.Parse("#C62828");
        }
    }

    private void OnServerPacket(Packet packet)
    {
        if (Vm is not { } vm)
        {
            return;
        }

        var text = Encoding.UTF8.GetString(packet.Data);   //包内容

        // 模块开关:这个功能已经关掉了,属于它的包一律不收(服务端也不会再发,这里是客户端兜底)。
        // 但 "err|该功能已关闭:xxx" 这种回包要照常放行:它就是告诉用户"这功能关了"的那句话,
        // 按包类型归属算又和请求同属一个模块,一起丢掉的话界面上永远看不到提示。
        if (!text.StartsWith("err|", StringComparison.Ordinal) && !ModuleState.PacketAllowed(packet.Type))
        {
            Logger.Log(LogLevel.Info, $"[ZXMC] 模块已关闭,丢弃包 {packet.Type}");
            return;
        }

        switch (packet.Type)
        {
            case Protocol.Notice:
                vm.ReceiveCard(text);
                _ = vm.AckMessageAsync(text);
                Logger.Log(LogLevel.Info, "[ZXMC] 收到公告:" + MessageCard.Summary(text));
                break;

            // 补发的一条历史消息(5004):本地已经有的会自己跳过
            case Protocol.MessageHistory:
                _ = vm.AckMessageAsync(text);
                Logger.Log(LogLevel.Info, vm.AddHistoryCard(text)
                    ? "[ZXMC] 补齐一条历史消息:" + MessageCard.Summary(text)
                    : "[ZXMC] 这条历史消息本地已经有了,跳过");
                break;

            // 补发结束(5006):负载是服务端一共发了多少条
            case Protocol.MessageHistoryDone:
                vm.OnHistoryDone(text);
                break;

            // 卡片动作的回执(5003):把服务端的话显示在状态栏
            case Protocol.CardActionAck:
                vm.ShowCardReply(text);
                break;

            // ---- 登录请求(6021):问玩家是/否,回答回 6022 ----
            case Protocol.LoginAsk:
            {
                var askParts = text.Split('|');   //拆分结果
                var askId = askParts.Length > 0 ? askParts[0].Trim() : "";
                var askPlayer = askParts.Length > 1 ? askParts[1].Trim() : "";
                var askIp = askParts.Length > 2 ? askParts[2].Trim() : "";
                var askGeo = askParts.Length > 3 ? askParts[3].Trim() : "";
                // 第五段是 ZXMC 自己上报的局域网地址(新服务端才给,老服务端没有这一段)
                var askLanIp = askParts.Length > 4 ? askParts[4].Trim() : "";
                _ = HandleLoginAskAsync(askId, askPlayer, askIp, askGeo, askLanIp);
                break;
            }

            // ---- 登录超时(624):五分钟没人点 ----
            case Protocol.LoginTimeout:
            {
                var lateParts = text.Split('|');   //拆分结果
                var latePlayer = lateParts.Length > 1 ? lateParts[1].Trim() : "";
                _ = MessageDialog.WarnAsync(this, "登录超时",
                    $"玩家 {latePlayer} 的登录请求超过 5 分钟未确认,已作废。\n让他重新进服即可重新发起。");
                break;
            }

            // ---- 绑定关系(6030):回答"我这个账号绑了哪些玩家",一行一个 ----
            case Protocol.BindList:
            {
                var line = text.Trim();

                // 服务端回 nobind —— 这个账号还没绑。服务端不再下发任何玩家名/绑定码:
                // 未绑定时代码属于玩家本人,自动填进来等于把别人的绑定码送到这个账号手上
                if (line.StartsWith("nobind", StringComparison.OrdinalIgnoreCase))
                {
                    RebuildUnbindList(new System.Collections.Generic.List<string>());
                    Logger.Log(LogLevel.Info, "[绑定] 当前账号未绑定");
                    break;
                }

                // 一行一个玩家,格式「玩家名=账号名」;只取等号左边
                var players = line.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(row => row.Split('=')[0].Trim())
                    .Where(name => name.Length > 0)
                    .ToList();

                RebuildUnbindList(players);
                Logger.Log(LogLevel.Info, players.Count > 0
                    ? $"[绑定] 当前账号绑定了 {players.Count} 个玩家:{string.Join(" , ", players)}"
                    : "[绑定] 当前账号还没有绑定");
                break;
            }

            // ---- 绑定/解绑回执(6027) ----
            case Protocol.BindAck:
            {
                // 服务端只校验了绑定码:真正落盘要用户在这里亲眼点一次确定(6031)
                if (text.StartsWith("pending|", StringComparison.OrdinalIgnoreCase))
                {
                    var pendingParts = text.Split('|');   //拆分结果
                    var pendingToken = pendingParts.Length > 1 ? pendingParts[1].Trim() : "";
                    var pendingPlayer = pendingParts.Length > 2 ? pendingParts[2].Trim() : "";
                    Logger.Log(LogLevel.Info, $"[绑定] 绑定码已校验,等待用户确认玩家 {pendingPlayer}");
                    BindOverlay.IsVisible = false;
                    _ = ConfirmBindAsync(pendingToken, pendingPlayer);
                    break;
                }

                var bindOk = text.StartsWith("ok|", StringComparison.OrdinalIgnoreCase);
                var bindDetail = text.Length > 3 ? text[3..] : text;
                Logger.Log(LogLevel.Info, $"[绑定] 服务端回执:{(bindOk ? "成功" : "失败")} {bindDetail}");

                if (BindAckArrived is { } handler)
                {
                    handler(bindOk, bindDetail);
                }
                else
                {
                    if (bindOk)
                    {
                        _ = MessageDialog.InfoAsync(this, "绑定成功", bindDetail);
                    }
                    else
                    {
                        _ = MessageDialog.WarnAsync(this, "操作失败", bindDetail);
                    }
                }
                break;
            }

            // 服务端配置(2002):目前是子服务端的消息保留天数
            case Protocol.ServerConfig:
                // 主界面已经在的时候收到的 202(重连 / 服务端重发):名单可能变了,再解析一次(幂等)
                ModuleState.Configure(text);
                vm.ApplyServerConfig(text);
                break;

            // 聊天后端的门牌与令牌(510):拿到它本服好友的私聊才走聊天后端
            case Protocol.ChatHello:
                ChatBridge.Configure(text);
                break;

            case Protocol.Push:
                if (!MessageCard.TryParsePush(text, out var target, out var cardText))
                {
                    Logger.Log(LogLevel.Warning, "[ZXMC] 定向推送的负载格式不对,已忽略");
                    break;
                }

                // "@all" = 全体推送:不做账号核对;别的目标要不是自己就丢掉(服务端已经过滤过,这里多一层保险)
                if (target.Length > 0 && !target.Equals("@all", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(target, ClientSession.User, StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Log(LogLevel.Info, $"[ZXMC] 定向推送的目标是 {target},不是当前账号,已忽略");
                    break;
                }

                vm.ReceiveCard(cardText);
                _ = vm.AckMessageAsync(cardText);
                Logger.Log(LogLevel.Info, "[ZXMC] 收到定向推送:" + MessageCard.Summary(cardText));
                break;

            // 好友列表(6051):列表窗开着就交给它画;开着的聊天窗顺带把备注同步一下
            case Protocol.FriendListReply:
                _friendsWindow?.FillList(text);
                SyncRemarks(text);
                break;

            // 好友备注回执(6066):交给刚发过 6065 的那个聊天窗
            case Protocol.FriendRemarkAck:
                ChatWindow.RemarkAck(text);
                break;

            // 好友申请列表(6057):列表窗只要红点,通知窗要整张列表
            case Protocol.FriendRequestsReply:
            {
                // 未处理条数就是这份列表的行数:谁问的、推来的都按这个数覆盖最准
                var requests = FriendCodec.ParseFriendRequests(text, out var badRequests);
                vm.SetFriendRequestCount(requests.Count);
                if (badRequests > 0)
                {
                    Logger.Log(LogLevel.Warning, $"[好友] 申请列表里有 {badRequests} 行认不出来,红点按能认出来的算");
                }

                Logger.Log(LogLevel.Info, $"[好友] 未处理申请 {requests.Count} 条,「好友」红点已同步");
                _friendsWindow?.FillRequests(text);
                FriendRequestsWindow.Current?.FillRequests(text);
                break;
            }

            // 好友事件(6062):有人加我 / 同意我 / 删了我 / 上线 / 下线
            case Protocol.FriendEvent:
                HandleFriendEvent(text);
                break;

            // 搜索结果(6064):通知窗会自己发 6063 查申请人名字,按请求编号认领,认不出的给加好友窗
            case Protocol.FriendSearchReply:
                if (FriendRequestsWindow.Current?.TakeSearchReply(packet.Id, text) != true)
                {
                    AddFriendWindow.Current?.FillResults(text);
                }

                break;

            // 头像(6008):存本地,列表重画
            case Protocol.FriendAvatarAck:
                if (FriendCodec.TryParseAvatarAck(text, out var avatarName, out var avatarBytes))
                {
                    _friendsWindow?.SaveAvatar(avatarName, avatarBytes);
                }

                break;

            // 收到好友私聊(4000):聊天窗开着就上屏,没开就只留个日志
            case Protocol.FriendMsg:
                HandleIncomingMessage(text);
                break;

            // 聊天记录(403):窗口自己按序号补上屏
            case Protocol.FriendMsgHistoryReply:
                ChatWindow.DeliverHistory(text);
                break;

            // 送达 / 已读回执(4004)
            case Protocol.FriendMsgReceipt:
                ChatWindow.DeliverReceipt(text);
                break;

            // 发消息 / 发申请 / 回申请 / 删好友的回执(4001 / 6055 / 6059 / 6061)
            case Protocol.FriendMsgAck:
                HandleMessageAck(text);
                break;

            // 回申请的回执(6059)先给通知窗:它要立刻把那一行摘掉并弹自己的提示;
            // 不是它发的那条才落到通用回执上
            case Protocol.FriendAnswerAck:
                if (FriendRequestsWindow.Current?.HandleAnswerAck(packet.Id, text) != true)
                {
                    HandleFriendReceipt(packet.Type, text);
                }

                // 服务端处理完申请不会推新的 657:自己再要一次,红点才会跟着少一条
                _ = vm.RequestFriendRequestsAsync();
                break;

            case Protocol.FriendRequestAck:
            case Protocol.FriendRemoveAck:
                HandleFriendReceipt(packet.Type, text);
                break;

            // 终端命令回执(6081):序号|ok|文本 或 序号|err|原因
            case Protocol.ConsoleResult:
                Vm?.Console.ApplyResult(text);
                break;

            // 终端持续输出(6082):服务器ID|一行文本
            case Protocol.ConsoleOutput:
                HandleConsoleOutput(text);
                break;

            // 终端服务器清单(6085)
            case Protocol.ConsoleServers:
                Vm?.Console.ApplyServers(text);
                break;
        }
    }

    /// <summary>682 负载是 <c>服务器ID|一行文本</c>:拆开交给终端,编号坏了就当没收到。</summary>
    private void HandleConsoleOutput(string payload)
    {
        var parts = payload.Split('|', 2);
        if (parts.Length < 2 || !int.TryParse(parts[0].Trim(), out var serverId))
        {
            return;
        }

        Vm?.Console.AppendOutput(serverId, parts[1]);
    }

    /// <summary>处理 6062:按事件种类刷新列表 / 在线状态 / 红点。</summary>
    private void HandleFriendEvent(string payload)
    {
        var parts = payload.Split('|', 2);
        var kind = parts[0].Trim();
        var other = parts.Length > 1 ? parts[1].Trim() : "";
        Logger.Log(LogLevel.Info, $"[ZXMC] 好友事件:{kind} {other}");

        switch (kind)
        {
            case Protocol.FriendEventKind.Online:
                _friendsWindow?.SetOnline(other, online: true);
                break;
            case Protocol.FriendEventKind.Offline:
                _friendsWindow?.SetOnline(other, online: false);
                break;
            case Protocol.FriendEventKind.Request:
                // 别人来申请:先加一让红点立刻亮;服务端紧接着会推 6057,真值以那一包为准
                if (Vm is { } requestVm)
                {
                    requestVm.BumpFriendRequestCount();
                    _ = requestVm.RequestFriendRequestsAsync();
                }

                _friendsWindow?.RefreshAll();
                FriendRequestsWindow.Current?.RefreshRequests();
                break;
            case Protocol.FriendEventKind.Remove:
                // 关系解除:列表重拉;开着的聊天窗必须立刻锁死,不然还能继续往里发
                _friendsWindow?.RefreshAll();
                FriendRequestsWindow.Current?.RefreshRequests();
                ChatWindow.FriendRemoved(other);
                Logger.Log(LogLevel.Info, $"[好友] 收到解除通知:{other},聊天窗已停");
                break;
            default:
                // 申请 / 同意:列表和红点都可能变,直接重新拉一遍最省心;
                // 同意之后对方那条申请就不该再留在通知窗里,通知窗也重拉
                _friendsWindow?.RefreshAll();
                FriendRequestsWindow.Current?.RefreshRequests();
                break;
        }
    }

    /// <summary>处理收到的私聊:窗口开着就上屏;没开就什么也不做(记录本来就在服务端,打开时会拉)。</summary>
    private void HandleIncomingMessage(string payload)
    {
        if (!FriendCodec.TryParseIncomingMessage(payload, out var fromId, out var message))
        {
            Logger.Log(LogLevel.Warning, "[ZXMC] 收到的私聊格式不对,已忽略");
            return;
        }

        if (!ChatWindow.Deliver(fromId, message))
        {
            Logger.Log(LogLevel.Info, $"[ZXMC] 收到 {fromId} 的消息,聊天窗没开");
        }

        // 跨服消息没有末句轮询可看,直接告诉列表:这一行有新消息,顶到最前
        _friendsWindow?.Touch(fromId);

        // 私聊只会改变好友行的末句与未读数,不碰申请列表:这里只重拉 650,
        // 别再顺手发 6056 —— 对方连发几条就是几个 6056,而服务端每收一个都要读一遍申请档
        _friendsWindow?.RefreshList();
    }

    /// <summary>处理 401:成功把序号与消息编号交回窗口;失败(err|编号|原因 或 err|原因)把红叹号标到对应气泡上。</summary>
    private void HandleMessageAck(string payload)
    {
        // 失败回包和成功回包格式完全不同,先分流再解析
        if (payload.StartsWith("err|", StringComparison.OrdinalIgnoreCase))
        {
            // 三段 err|编号|原因 能精确定位气泡;两段的旧格式只能标最近一条待回执的
            if (FriendCodec.TryParseMessageError(payload, out var failedId, out var reason))
            {
                Logger.Log(LogLevel.Warning, $"[ZXMC] {ClientSession.User} 私聊没发出去({failedId}):{reason}");
                ChatWindow.FailById(failedId, reason);
            }
            else
            {
                var fallbackReason = payload[4..].Trim();
                Logger.Log(LogLevel.Warning, $"[ZXMC] {ClientSession.User} 私聊没发出去:{fallbackReason}");
                ChatWindow.FailLastPending(fallbackReason);
            }

            return;
        }

        if (!FriendCodec.TryParseMessageAck(payload, out var messageId, out var seq, out var duplicate))
        {
            Logger.Log(LogLevel.Warning, $"[ZXMC] 私聊回执格式不对:{payload}");
            return;
        }

        ChatWindow.Ack(messageId, seq, duplicate);

        // 跨服那条已经落到服务端了,列表里的「最后一句」还是旧的:补一次 650(内部有节流)
        _friendsWindow?.RefreshList();
    }

    /// <summary>651 回来时把备注同步到开着的聊天窗:在别的窗口改了备注,这边标题也要跟着变。</summary>
    private static void SyncRemarks(string payload)
    {
        var entries = FriendCodec.ParseFriendList(payload, out var badLines);
        if (badLines > 0)
        {
            Logger.Log(LogLevel.Warning, $"[好友] 好友列表里有 {badLines} 行读不出来,备注同步跳过这些行");
        }

        foreach (var entry in entries)
        {
            ChatWindow.ForPeer(entry.Id)?.ApplyRemark(entry.Remark);
        }
    }

    /// <summary>处理好友相关的回执:失败就把服务端说的原因给玩家看。</summary>
    private void HandleFriendReceipt(ushort type, string payload)
    {
        var ok = payload.StartsWith("ok", StringComparison.OrdinalIgnoreCase);
        var reason = ok ? "" : payload.Replace("err|", "", StringComparison.OrdinalIgnoreCase);

        if (ok)
        {
            Logger.Log(LogLevel.Info, $"[ZXMC] 好友回执 {type} 成功");
            return;
        }

        Logger.Log(LogLevel.Warning, $"[ZXMC] 好友回执 {type} 失败:{reason}");
        _ = MessageDialog.ConfirmAsync(this, "操作没成功", reason.Length > 0 ? reason : "服务端没有说明原因");
    }




    /// <summary>
    /// 开关只换"材料",不碰窗口材质:
    /// 亚克力 = 壁纸按 Fluent 模糊 30;半透明 = 不模糊、表面 60% —— 就是单纯的半透明。
    /// 透明窗口必须给一个"几乎全透明的底",DWM 才会持续合成,不会残留上一帧(那看着就像复制了一层窗口)。
    /// </summary>
    private void ApplyMaterial(bool acrylic)
    {
        // BlurEffect 不是控件、拿不到 x:Name 字段,所以直接给壁纸这一层换效果
        WallpaperImage.Effect = acrylic ? new BlurEffect { Radius = ThemeManager.GlassBlurRadius } : null;

        Background = acrylic
            ? Brushes.Transparent
            : new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
    }

    /// <summary>样式切换后消息面板仍处于展开态:按几何展开态(跨两列)登记,设置页里隐藏面板也重算;等下一次布局走完按 RootGrid 的列宽写面板宽度。</summary>
    private bool _resizeExpandedMessagesOnLayout;

    /// <summary>把当前主界面样式套到主窗口:根网格列宽、侧栏紧凑类名、品牌区切换,并登记展开态消息面板的宽度重算。</summary>
    private void ApplyUiStyle(object? sender, EventArgs e)
    {
        var compact = UiStyleManager.IsCompact;
        RootGrid.ColumnDefinitions = new ColumnDefinitions(compact ? "65,*" : "236,*");
        RootGrid.Classes.Set("compact", compact);
        ClassicBrand.IsVisible = !compact;
        CompactBrand.IsVisible = compact;

        // 宿主宽度要等根网格按新列宽重新布局完才准,此处只登记,实际宽度在 OnMainLayoutUpdated 里写;
        // 只看几何展开态:设置页里面板自身 IsVisible 为假,但列与跨列仍是展开值,看 IsVisible 会漏登记
        _resizeExpandedMessagesOnLayout = this.FindControl<Border>("MessagesPanel") is { } panel
            && IsMessagesExpanded(panel);
    }

    /// <summary>布局完成后把展开态消息面板贴到新的宿主宽度(左右各留 10,下限 320);停靠态宽 312 不在这里动。</summary>
    private void OnMainLayoutUpdated(object? sender, EventArgs e)
    {
        if (!_resizeExpandedMessagesOnLayout)
        {
            return;
        }

        if (this.FindControl<Border>("MessagesPanel") is not { } panel || !IsMessagesExpanded(panel))
        {
            _resizeExpandedMessagesOnLayout = false;
            return;
        }

        // 切样式发生在设置页时面板被隐藏,量面板父级的宽度拿到的是旧值;RootGrid 始终参与布局
        var sidebarWidth = RootGrid.ColumnDefinitions[0].ActualWidth;
        var hostWidth = RootGrid.Bounds.Width - sidebarWidth;
        if (hostWidth <= 0 || sidebarWidth <= 0)
        {
            // 根网格还没按新列宽排过版,保留登记等下一次布局再算
            return;
        }

        _resizeExpandedMessagesOnLayout = false;
        // 切换样式要一步到位,不能沿用上次展开留下的 500ms 宽度过渡慢慢滑
        panel.Transitions = null;
        panel.Width = Math.Max(320, hostWidth - 20);
    }

    /// <summary>消息面板是否处于展开态:展开时横跨右侧内容网格的两列,停靠时只占第 1 列;比看宽度可靠,收起动画中宽度还没回到 312。</summary>
    private static bool IsMessagesExpanded(Border panel)
        => Grid.GetColumn(panel) == 0 && Grid.GetColumnSpan(panel) == 2;

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>一条提示条刚摆上来:下一帧加上 in 类,让它从左上角外面"滑进来";到点再摘掉 in 类滑回去, 动画放完才把这条从列表里去掉。</summary>
    private async void OnToastLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Border toast)
        {
            return;
        }

        try
        {
            await Task.Delay(20);
            toast.Classes.Add("in");      // 触发 RenderTransform 过渡:-400px → 0

            if (toast.DataContext is not ToastItem item)
            {
                return;
            }

            await Task.Delay(item.Milliseconds);
            toast.Classes.Remove("in");   // 滑回左上角

            await Task.Delay(300);
            Vm?.RemoveToast(item);
        }
        catch (Exception ex)
        {
            // 窗口关掉 / 控件已销毁:提示条跟着窗口一起没了,不当错误
            Logger.Log(LogLevel.Info, "[ZXMC] 提示条收起时打扰了一下:" + ex.Message);
        }
    }

    /// <summary>启动检查更新:设置里关了就不查,查到新版本弹更新窗</summary>
    private async Task CheckUpdateOnStartupAsync()
    {
        if (ClientConfig.Get("update.mode", "prompt") == "off")
        {
            return;
        }

        // 等主界面稳下来再发请求,别跟首屏抢时间
        await Task.Delay(2500);
        if (!IsVisible)
        {
            return;
        }

        var info = await UpdateService.CheckAsync(useCache: true);
        if (info is null)
        {
            Vm?.ShowToast("检查更新失败,可在设置→下载里手动重试", ToastKind.Warning);
            return;
        }

        if (!info.HasUpdate)
        {
            return;
        }

        await UpdateWindow.ShowAsync(this, info);
    }

    /// <summary>标题栏拖动窗口;双击在最大化 / 还原之间切换。</summary>
    private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            return;
        }

        BeginMoveDrag(e);
    }

    /// <summary>点最小化按钮:窗口最小化。</summary>
    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>点右上角关闭按钮:关掉这个窗口。</summary>
    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>把各页的子功能清单交给通用子功能页。页面与分区的对应关系写在这张表里,卡片本身来自模块登记处。</summary>
    private void RefreshFunctionPages()
    {
        if (Vm is null)
        {
            return;
        }

        // 页面名 → (分区编号, 页面标题)。标题写法沿用旧界面,管理端四个带「类」「/」字样
        (string Page, string Section, string Title)[] pages =
        [
            ("CommunityPage", ModuleIds.NavCommunity, "社区"),
            ("OrganizationPage", ModuleIds.NavOrganization, "组织"),
            ("ManagePage", ModuleIds.NavManage, "管理"),
            ("AdminServerPage", ModuleIds.NavAdminServer, "MC 服务器管理类"),
            ("AdminFunctionPage", ModuleIds.NavAdminFunction, "功能类"),
            ("AdminZxmPage", ModuleIds.NavAdminZxm, "ZXM 管理"),
            ("AdminQueryPage", ModuleIds.NavAdminQuery, "查询/统计"),
        ];

        foreach (var (page, section, title) in pages)
        {
            this.FindControl<FunctionPickerView>(page)?.SetContent(title, ModuleRegistry.CardsOf(section));
        }
    }

    /// <summary>回默认页。</summary>
    private void OnLogoClick(object? sender, RoutedEventArgs e) => Vm?.ClearSelection();

    /// <summary>切页面。</summary>
    private void OnNavItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: NavItem item }) return;

        // 模块关掉的分区:导航项本来就藏起来了,这里再挡一次(键盘 / 自动化也点不进来)
        if (!item.IsVisible)
        {
            return;
        }

        // 好友是独立窗体(好友条 + 聊天窗),不进主界面内容区
        if (item.Label == "好友")
        {
            ShowFriendsWindow();
            return;
        }

        Vm?.SelectNav(item);
    }

    // 独立的好友窗口;打开过就复用。
    private FriendsWindow? _friendsWindow;

    /// <summary>打开(或激活)好友条窗体。</summary>
    private void ShowFriendsWindow()
    {
        if (_friendsWindow is not null)
        {
            // 最小化时 IsVisible 仍然是 true,Activate 不会把它还原 —— 得先把状态摆回 Normal
            if (_friendsWindow.WindowState == WindowState.Minimized)
            {
                _friendsWindow.WindowState = WindowState.Normal;
            }

            _friendsWindow.Activate();
            return;
        }

        _friendsWindow = new FriendsWindow();
        WindowPlacement.PlaceAt(_friendsWindow, this);
        _friendsWindow.Closed += (_, _) => _friendsWindow = null;
        _friendsWindow.Show();
    }

    /// <summary>
    /// 功能被关掉之后,把它已经开着的窗口收掉(好友条 / 聊天窗 / 镜像窗等)。
    /// 从桌面生命周期里把现有窗口过一遍,按窗口类型找它属于哪个模块,模块关了就 Close。
    /// </summary>
    private void CloseWindowsOfDisabledModules()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        foreach (var window in desktop.Windows.ToList())   // Close 会改窗口集合,先拷一份再遍历
        {
            var module = ModuleOf(window);
            if (module.Length == 0 || ModuleState.IsOn(module))
            {
                continue;
            }

            Logger.Log(LogLevel.Info,
                $"[ZXMC] 模块「{ModuleCatalog.TitleOf(module)}」已关闭,收掉窗口:{window.GetType().Name}");
            window.Close();
        }
    }

    /// <summary>这个窗口属于哪个模块;不认识的窗口返回空串(= 不受模块开关控制,永远留着)。</summary>
    private static string ModuleOf(Window window) => window switch
    {
        FriendsWindow or ChatWindow or AddFriendWindow or AddFriendRequestWindow or FriendRequestsWindow
            => ModuleIds.NavFriends,
        MirrorWindow => ModuleIds.ManageSource,
        _ => "",
    };

    /// <summary>左下角按钮:消息面板 500ms 内滑开铺满,再点收回 312</summary>
    private void OnOpenMessagesFullClick(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<Border>("MessagesPanel") is not { } panel)
        {
            return;
        }

        var full = Math.Abs(panel.Width - 312) < 1;
        if (!full)
        {
            // 手动收回保留 500ms 滑回动画,并补齐对齐与边距回到 axaml 默认布局
            CollapseMessagesPanel(animated: true);
            return;
        }

        panel.Transitions = CreateWidthTransition();

        // 图标跟着换状态:展开后显示「收起」
        if (this.FindControl<Avalonia.Controls.Shapes.Path>("PanelToggleIcon") is { } toggleIcon)
        {
            toggleIcon.Data = Avalonia.Media.Geometry.Parse(Models.Icons.PanelExpand);
        }

        var hostWidth = (panel.Parent as Control)?.Bounds.Width ?? 1000;
        Grid.SetColumn(panel, 0);
        Grid.SetColumnSpan(panel, 2);
        panel.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        panel.ZIndex = 10;
        panel.Margin = new Avalonia.Thickness(10);   // 四边都留 10,与右侧一致
        panel.Width = System.Math.Max(320, hostWidth - 20);   // 左 10 + 右 10
    }

    /// <summary>宽度过渡:0.5 秒缓出,看着是平滑滑开。</summary>
    private static Transitions CreateWidthTransition() => new()
    {
        new DoubleTransition
        {
            Property = Border.WidthProperty,
            Duration = System.TimeSpan.FromMilliseconds(500),
            Easing = new CubicEaseOut(),
        },
    };

    /// <summary>把消息面板收回默认态(网格列、跨度、宽度、对齐、边距、层级、图标)。animated 为 true 时走 500ms 收起过渡:回主界面与手动收起共用这一条节奏;false 时清掉过渡即时定格。</summary>
    private void CollapseMessagesPanel(bool animated = false)
    {
        if (this.FindControl<Border>("MessagesPanel") is not { } panel)
        {
            return;
        }

        panel.Transitions = animated ? CreateWidthTransition() : null;
        if (this.FindControl<Avalonia.Controls.Shapes.Path>("PanelToggleIcon") is { } toggleIcon)
        {
            toggleIcon.Data = Avalonia.Media.Geometry.Parse(Models.Icons.PanelCollapse);
        }

        Grid.SetColumn(panel, 1);
        Grid.SetColumnSpan(panel, 1);
        panel.Width = 312;
        panel.ZIndex = 0;
        panel.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch;
        panel.Margin = new Avalonia.Thickness(0, 8, 10, 10);
    }

    private MainViewModel? _messagePanelVm;  // 已订阅 HomeLanded 的视图模型:DataContext 换实例时先退订旧的

    /// <summary>跟随 DataContext 订阅回主界面事件,同一实例只挂一次。</summary>
    private void AttachMessagesPanelVm()
    {
        var vm = Vm;
        if (ReferenceEquals(vm, _messagePanelVm))
        {
            return;
        }

        if (_messagePanelVm is not null)
        {
            _messagePanelVm.HomeLanded -= OnVmHomeLanded;
        }

        _messagePanelVm = vm;
        if (vm is not null)
        {
            vm.HomeLanded += OnVmHomeLanded;
        }
    }

    /// <summary>落到主界面就收起消息面板:各入口最终都经 ApplyView 落主界面并发 HomeLanded,已在主界面再回主界面也发,这里一处全覆盖。与手动收起同走 500ms 过渡。</summary>
    private void OnVmHomeLanded() => CollapseMessagesPanel(animated: true);

    /// <summary>删除本地消息。</summary>
    private void OnDeleteMessageClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: MessageItem item } && Vm is { } vm)
        {
            vm.DeleteMessage(item);
        }
    }

    /// <summary>卡片上的按钮:把"点了哪个按钮 + 卡片里填 / 选的内容"上报给服务端。 选择卡片带的是下拉框里选的项,填空卡片带的是输入框里的字。</summary>
    private void OnCardActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Content: string action, DataContext: MessageItem item } && Vm is { } vm)
        {
            var input = item.Kind == MessageKind.Select ? item.SelectedOption : item.InputText;
            _ = vm.SendCardActionAsync(item, action, input);
        }
    }

    /// <summary>帮助:打开在线帮助页(官网 zxm.zincms.top)。</summary>
    private async void OnHelpClick(object? sender, RoutedEventArgs e)
        => await OpenUrlAsync("http://zxm.zincms.top/help.html", "帮助");

    /// <summary>反馈:打开 GitHub 仓库的 issues。</summary>
    private async void OnFeedbackClick(object? sender, RoutedEventArgs e)
        => await OpenUrlAsync("https://github.com/weiqi114514/ZincXManager/issues", "反馈");

    /// <summary>用系统默认浏览器打开链接(Avalonia 12 里 Launcher 是 TopLevel 的实例属性)。</summary>
    private async Task OpenUrlAsync(string url, string what)
    {
        try
        {
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher is null)
            {
                Logger.Log(LogLevel.Warning, $"[ZXMC] 拿不到 Launcher,无法打开{what}: {url}");
                return;
            }

            await launcher.LaunchUriAsync(new Uri(url));
            Logger.Log(LogLevel.Info, $"[ZXMC] 打开{what}: {url}");
        }
        catch (Exception ex)
        {
            Logger.Log(LogLevel.Error, $"[ZXMC] 打开{what}失败 {url}: {ex.Message}");
        }
    }
    /// <summary>心跳 + 自动重连。 每 5 秒查一次连接:掉线先弹红色提示「与服务端的连接已断开,尝试重连」, 之后每 5 秒重连一次,提示「正在重连 N/5」;连上了弹绿色提示并清零计数。</summary>
    private Avalonia.Threading.DispatcherTimer? _heartbeat;
    private int _reconnectAttempt;
    private bool _reconnecting;
    private string _lastReconnectError = "";
    private bool _updateNotified;   //强制更新的提示已经弹过,别每 5 秒弹一次

    /// <summary>
    /// 服务端要求更新客户端:停掉自动重连、关主界面回到连接页并说明原因。
    /// <para>版本没变,重连只会被同样拒绝 —— 继续每 5 秒重连一次既没用,也会把服务端的失败计数刷满。</para>
    /// </summary>
    private void OnUpdateRequired(string reason)
    {
        if (_updateNotified)
        {
            return;
        }

        _updateNotified = true;
        _heartbeat?.Stop();
        Logger.Log(LogLevel.Warning, "[ZXMC] 服务端要求更新客户端,已停止自动重连:" + reason);

        var text = reason.StartsWith("err|", StringComparison.Ordinal) ? reason[4..] : reason;   //去掉回执前缀
        AppWindows.ShowConnectWithError(
            (text.Trim().Length > 0 ? text.Trim() : "本服已开启强制更新。") + "\n\n请更新客户端后重连,更新方式见官网下载页。",
            "需要更新客户端", "本服开启了强制更新,旧版本无法登录");
    }

    private void StartHeartbeat()
    {
        if (_heartbeat is not null) { return; }
        _heartbeat = new Avalonia.Threading.DispatcherTimer { Interval = System.TimeSpan.FromSeconds(5) };
        _heartbeat.Tick += async (_, _) => await HeartbeatAsync();
        _heartbeat.Start();
    }

    /// <summary>心跳:断了重连,5 次失败切回连接页。</summary>
    private async Task HeartbeatAsync()
    {
        var connect = ClientSession.Connect;
        if (connect is null) { return; }

        // 还连着:如果之前断过,提示已恢复
        if (connect.LinkAlive)
        {
            if (_reconnectAttempt > 0)
            {
                _reconnectAttempt = 0;
                Vm?.ShowToast("已重新连接服务端", ToastKind.Success);
            }
            return;
        }

        if (_reconnecting) { return; }

        // 第一次发现断线:先明确告诉用户
        if (_reconnectAttempt == 0)
        {
            Vm?.ShowToast("与服务端的连接已断开,尝试重连", ToastKind.Error, 5000);
        }

        if (_reconnectAttempt >= 5)
        {
            // 5 次都没连上:关掉主界面,切回连接流程窗体,并把失败原因弹给用户
            var reason = string.IsNullOrWhiteSpace(_lastReconnectError)
                ? "与服务端的连接已断开,自动重连 5 次均未成功。"
                : ("与服务端的连接已断开,自动重连 5 次均未成功。\n\n最近一次错误:" + _lastReconnectError);
            _heartbeat?.Stop();
            AppWindows.ShowConnectWithError(reason);
            return;
        }

        _reconnectAttempt++;
        Vm?.ShowToast($"正在重连 {_reconnectAttempt}/5", ToastKind.Error, 5000);

        _reconnecting = true;
        try
        {
            await connect.ConnectAsync();
            if (connect.LinkAlive)
            {
                _reconnectAttempt = 0;
                Vm?.ShowToast("已重新连接服务端", ToastKind.Success);
                _ = connect.ReloginAsync();   // 重连后自动重登,不然绑定/头像这些会报「请先登录」
            }
        }
        catch (Exception ex)
        {
            _lastReconnectError = ex.Message;
            Logger.Log(LogLevel.Warning, "[ZXMC] 自动重连失败:" + ex.Message);
        }
        finally
        {
            _reconnecting = false;
        }
    }


    // ---- 右下角手柄拖拽 ----
    private Point _gripStart;
    private Size _gripStartSize;
    private bool _gripDragging;

    /// <summary>按下手柄,开始拉伸。</summary>
    private void OnGripPressed(object? sender, PointerPressedEventArgs e)
    {
        _gripDragging = true;
        _gripStart = e.GetPosition(this);
        _gripStartSize = new Size(Width, Height);
        e.Pointer.Capture((IInputElement?)sender);
        e.Handled = true;
    }

    /// <summary>拖手柄改窗口大小。</summary>
    private void OnGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_gripDragging) { return; }
        var p = e.GetPosition(this);
        Width = Math.Max(MinWidth, _gripStartSize.Width + (p.X - _gripStart.X));
        Height = Math.Max(MinHeight, _gripStartSize.Height + (p.Y - _gripStart.Y));
        e.Handled = true;
    }

    /// <summary>结束拉伸。</summary>
    private void OnGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        _gripDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    // ---------- ESC 返回 ----------
    private readonly EscapeGesture _escape = new(EscapeGesture.SystemDoubleClickMs());
    private bool _escHeld;  // ESC 物理按下状态:滤掉长按自动重复(Avalonia 12 的 KeyEventArgs 没有 IsRepeat)

    /// <summary>清掉长按标记与连击计时。</summary>
    private void ResetEscapeInput()
    {
        _escHeld = false;
        _escape.Reset();
    }

    /// <summary>任何点击都结束上一轮连击,避免两次无关的 ESC 被算成双击。</summary>
    private void OnAnyPointerPressed(object? sender, PointerPressedEventArgs e) => ResetEscapeInput();

    /// <summary>主窗口 ESC:绑定覆盖层先关;输入控件聚焦不抢;只读终端输出有选区时只清选区不导航;单击返回上一级,窗口内双击回主界面。</summary>
    private void OnMainKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || e.Handled)
        {
            return;
        }

        // 覆盖层打开时焦点常落在验证码输入框里,ESC 仍先关覆盖层且不算连击
        if (BindOverlay.IsVisible)
        {
            if (_escHeld)
            {
                e.Handled = true;
                return;
            }

            _escHeld = true;
            BindOverlay.IsVisible = false;
            _escape.Reset();
            e.Handled = true;
            return;
        }

        if (IsInputFocused())
        {
            _escape.Reset();
            return;
        }

        // 只读终端输出区拖选后按 ESC 本意是取消选区,不能直接离页把选区一起丢掉
        if (ClearReadOnlySelection())
        {
            _escHeld = true;      // 长按自动重复的下一拍不能再当成新的 ESC 导航出去
            _escape.Reset();      // 这一下只清选区,不计入单击/双击连击
            e.Handled = true;
            return;
        }

        if (_escHeld)
        {
            e.Handled = true;
            return;
        }

        _escHeld = true;
        e.Handled = true;
        switch (_escape.Press(Environment.TickCount64))
        {
            case EscapeAction.Home:
                Vm?.GoHome();
                break;
            case EscapeAction.Back:
                Vm?.GoBackOne();
                break;
        }
    }

    /// <summary>松开 ESC 才允许下一次算新的按下。</summary>
    private void OnMainKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _escHeld = false;
        }
    }

    /// <summary>焦点是否在输入控件或下拉弹层里(弹层属于另一个 TopLevel)。</summary>
    private bool IsInputFocused()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (focused is null)
        {
            return false;
        }

        if (focused is Visual v && TopLevel.GetTopLevel(v) is { } top && !ReferenceEquals(top, this))
        {
            return true;
        }

        // 隐藏/禁用的控件拿不到真实输入,不当作输入焦点
        if (focused is Control c && (!c.IsEffectivelyVisible || !c.IsEffectivelyEnabled))
        {
            return false;
        }

        for (var el = focused as StyledElement; el is not null; el = el.Parent)
        {
            switch (el)
            {
                case TextBox { IsReadOnly: false }:
                case AutoCompleteBox:
                case NumericUpDown:
                    return true;
            }
        }

        return false;
    }

    /// <summary>焦点在只读文本框(终端输出区)且有非空选区时清掉选区并返回 true;否则返回 false。</summary>
    private bool ClearReadOnlySelection()
    {
        for (var el = FocusManager?.GetFocusedElement() as StyledElement; el is not null; el = el.Parent)
        {
            if (el is TextBox { IsReadOnly: true } box)
            {
                if (box.SelectionStart == box.SelectionEnd)
                {
                    return false;
                }

                box.ClearSelection();
                return true;
            }
        }

        return false;
    }
}
