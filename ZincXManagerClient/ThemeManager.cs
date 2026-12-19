using System;  // 基础类型 / 常用静态方法
using System.Collections.Generic;  // 集合:材质链比较与已挂载窗口登记
using System.Linq;  // SequenceEqual:判断材质链是否已经一致
using Avalonia;  // 界面框架入口
using Avalonia.Controls;  // 窗口与控件
using Avalonia.Controls.ApplicationLifetimes;  // 桌面应用生命周期
using Avalonia.Media;  // 画刷 / 颜色 / 几何
using ZincXManagerClient.Models;  // 客户端自身
using ZincXManagerShared.Logging;  // 共享库

namespace ZincXManagerClient;

/// <summary>
/// 配色切换:把选中的配色写进应用级资源,界面里用 {DynamicResource ThemeXxx} 的地方会立刻变。
///
/// <para>键名:</para>
/// <code>
/// ThemePrimary / ThemePrimaryDark / ThemePrimaryHover / ThemeSecondary / ThemeLight / ThemeMuted  → 画刷
/// ThemePrimaryColor / ThemeSecondaryColor / ThemeMutedColor                                        → 颜色(给渐变色标用)
/// ThemePage / ThemePanelBorder                                                                     → 带透明度的画刷
/// ThemePanelSolid                                                                                  → 纯白不透明画刷(实心面板,不随滑杆变)
/// ThemeSubNavSelected                                                                              → 设置页左侧选中项底色(亚克力档纯白半透明随滑杆,非亚克力档纯白不透明)
/// </code>
/// </summary>
internal static class ThemeManager
{
    /// <summary>当前配色。</summary>
    public static ThemeOption Current { get; private set; } = Themes.Default;

    /// <summary>当前是否开启亚克力。</summary>
    public static bool GlassEnabled { get; private set; } = true;

    /// <summary>半透明档不透明度的默认值(%)—— 只在 config.ini 没写 alpha 时用一次,之后以 config 为准。</summary>
    public const int DefaultAlpha = 90;

    /// <summary>当前半透明档的表面不透明度(%):读 config.ini 的 alpha(默认 90),个性化滑杆可改。</summary>
    public static int SurfaceAlpha { get; private set; } = DefaultAlpha;

    /// <summary>亚克力开关变化时通知界面(主窗口据此调壁纸模糊半径与窗口材质)。</summary>
    public static event Action<bool>? GlassChanged;

    /// <summary>Fluent 亚克力模糊半径(Windows 的亚克力就是 30)。</summary>
    public const double GlassBlurRadius = 30;

    /// <summary>
    /// 这台设备的合成器是否真会给窗口背景模糊。
    ///
    /// <para>Windows 由 DWM 做亚克力、macOS 由窗口服务器做 vibrancy;
    /// Linux 只有 KWin 认 <c>_KDE_NET_WM_BLUR_BEHIND_REGION</c>(Muffin / Mutter / Xfwm 一律不给),
    /// 所以按桌面环境判一次 —— 拿不到模糊时玻璃档按「可读模式」画,见 <see cref="ApplySurface"/>。</para>
    /// </summary>
    public static bool SystemBlurAvailable { get; } = DetectSystemBlur();

    /// <summary>已挂过 Opened 诊断的窗口(切开关会重复进来,重复挂会一次刷好几行日志)。</summary>
    private static readonly HashSet<Window> _materialHooked = [];

    /// <summary>探测本机合成器给不给背景模糊:Windows / macOS 给,Linux 只认 KDE(KWin)。</summary>
    private static bool DetectSystemBlur()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            return true;
        }

        // 桌面名散在好几个变量里(Plasma 写 KDE_FULL_SESSION / XDG_SESSION_DESKTOP,Mint 写 X-Cinnamon);
        // 从终端或 ssh 里起进程时这些可能一个都没有,那就只能按"拿不到模糊"处理
        string[] keys = ["XDG_CURRENT_DESKTOP", "XDG_SESSION_DESKTOP", "DESKTOP_SESSION", "KDE_FULL_SESSION"];
        var desktop = string.Join(" ", keys
            .Select(Environment.GetEnvironmentVariable)
            .Where(value => !string.IsNullOrWhiteSpace(value))).ToUpperInvariant();
        return desktop.Contains("KDE") || desktop.Contains("KWIN");
    }

    /// <summary>按平台向系统申请的材质链:Windows 要亚克力,macOS 与 Linux 要 Blur(只有 KWin 真给)。</summary>
    private static IReadOnlyList<WindowTransparencyLevel> WantedLevels => OperatingSystem.IsWindows()
        ? GlassEnabled
            ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent]
            : [WindowTransparencyLevel.Transparent]
        : GlassEnabled
            ? [WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent]
            : [WindowTransparencyLevel.Transparent];

    /// <summary>
    /// 给一个窗口定材质:按平台申请(见 <see cref="WantedLevels"/>)。
    ///
    /// <para>材质链没变就不重设 —— 运行中重设 <see cref="Window.TransparencyLevelHint"/> 会让 Windows 重建窗口,
    /// 屏幕上会闪出"像多了一个窗口"的东西。</para>
    /// </summary>
    public static void ApplyWindowMaterial(Window window)
    {
        var wanted = WantedLevels;
        if (!wanted.SequenceEqual(window.TransparencyLevelHint ?? []))
        {
            window.TransparencyLevelHint = wanted;
        }

        // 记一行:出问题时能直接从日志看出这一档向系统要的是什么材质
        Logger.Log(LogLevel.Info,
            $"[ZXMC] 窗口材质:{window.GetType().Name} → 请求 [{string.Join(", ", wanted)}]");

        if (!_materialHooked.Add(window))
        {
            return;
        }

        // 诊断:开窗后把"系统实际批的材质"也记下来 —— 请求了模糊不等于真拿到了,
        // 拿不到时窗口就是纯透明 = 看着像半透明(这正是"亚克力变半透明"的根因判定点)。
        window.Opened += (_, _) =>
        {
            var actual = window.ActualTransparencyLevel;
            var asked = window.TransparencyLevelHint ?? [];   // 未设过时为 null,日志里按空链显示
            Logger.Log(LogLevel.Info,
                $"[ZXMC] 材质实测:{window.GetType().Name} 请求=[{string.Join(", ", asked)}] " +
                $"实际={actual} 系统模糊={(SystemBlurAvailable ? "有" : "无")}");
        };
    }

    /// <summary>启动时按配置应用一次(配色 + 亚克力开关)。</summary>
    public static void ApplySaved()
    {
        Apply(Themes.Find(ClientConfig.GetOrEmpty("theme")), save: false);

        // 没配过就是开;config 里 glass=0 表示关
        ApplyGlass(ClientConfig.GetOrEmpty("glass") != "0", save: false);

        // 半透明档的不透明度:以 config.ini 的 alpha 为准;没配过/非法就写入默认值 90,之后一切读 config
        var raw = ClientConfig.GetOrEmpty("alpha").Trim();
        if (!int.TryParse(raw, out var alpha))
        {
            if (raw.Length > 0)
            {
                Logger.Log(LogLevel.Warning, $"[ZXMC] config.ini 的 alpha 不合法({raw}),已重置为 90");
            }

            ClientConfig.Set("alpha", DefaultAlpha.ToString());
            alpha = DefaultAlpha;
            Logger.Log(LogLevel.Info, $"[CONFIG]alpha 未配置,已写入默认值 {DefaultAlpha}(半透明样式不透明度)");
        }

        ApplyAlpha(alpha, save: false);

        // 记一次:拿不到系统模糊时玻璃档会降级成可读模式,日志里要能直接看出原因
        Logger.Log(LogLevel.Info, SystemBlurAvailable
            ? "[ZXMC] 系统背景模糊:可用(玻璃档走真模糊)"
            : "[ZXMC] 系统背景模糊:不可用(合成器不给,玻璃档按可读模式画:只有侧栏透)");
    }

    /// <summary>开关亚克力。 开 = 壁纸按 Fluent 亚克力模糊(半径 30)、表面着色 80%; 关 = 不模糊、表面降到 60% 的纯半透明。</summary>
    public static void ApplyGlass(bool enabled, bool save = true)
    {
        GlassEnabled = enabled;

        if (save)
        {
            ClientConfig.Set("glass", enabled ? "1" : "0");
        }

        ApplySurface();

        // 已经打开的窗口要一起换材质:亚克力档申请模糊,半透明档只申请 Transparent,
        // 不然切了开关窗口还是旧材质(半透明档看起来还像亚克力)
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            foreach (var window in desktop.Windows)
            {
                ApplyWindowMaterial(window);
            }
        }

        GlassChanged?.Invoke(enabled);
        Logger.Log(LogLevel.Info, $"[ZXMC] 亚克力已{(enabled ? "开启" : "关闭")}");
    }

    /// <summary>切换配色;<paramref name="save"/> 为真时写进 config.ini。</summary>
    public static void Apply(ThemeOption theme, bool save = true)
    {
        Current = theme;

        foreach (var item in Themes.All)
        {
            item.IsSelected = ReferenceEquals(item, theme);
        }

        if (save)
        {
            ClientConfig.Set("theme", theme.Name);
        }

        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        resources["ThemePrimary"] = Solid(theme.Primary);
        resources["ThemePrimaryDark"] = Solid(theme.PrimaryDark);
        resources["ThemePrimaryHover"] = Solid(theme.PrimaryHover);
        resources["ThemeSecondary"] = Solid(theme.Secondary);
        resources["ThemeLight"] = Solid(theme.Light);
        resources["ThemeMuted"] = Solid(theme.Muted);

        resources["ThemePrimaryColor"] = Color.Parse(theme.Primary);

        // 勾选框 / 单选框 / 滑块的强调色读的是这几个系统键,不改它们就不会跟主题走
        resources["SystemAccentColor"] = Color.Parse(theme.Primary);
        resources["SystemAccentColorLight1"] = Color.Parse(theme.PrimaryHover);
        resources["SystemAccentColorLight2"] = Color.Parse(theme.PrimaryHover);
        resources["SystemAccentColorLight3"] = Color.Parse(theme.PrimaryHover);
        resources["SystemAccentColorDark1"] = Color.Parse(theme.PrimaryDark);
        resources["SystemAccentColorDark2"] = Color.Parse(theme.PrimaryDark);
        resources["SystemAccentColorDark3"] = Color.Parse(theme.PrimaryDark);
        resources["ThemeSecondaryColor"] = Color.Parse(theme.Secondary);
        resources["ThemeMutedColor"] = Color.Parse(theme.Muted);

        // 页面底 / 面板描边:用主题色淡淡铺一层
        // 表面一律中性色(白/浅灰),主题色只用于强调 —— 这样任何配色看起来都"正常"
        resources["ThemeWindow"] = Solid("#F2F5F8");
        resources["ThemePanelBorder"] = Solid("#598C9AA5");             // 描边:中性灰 35%

        ApplySurface();                                                 // 表面(受亚克力开关影响)
        resources["ThemeOnRail"] = Solid("#FFFFFFFF");                 // 左栏前景:纯白
        resources["ThemeOnRailSoft"] = Solid("#A6FFFFFF");               // 左栏前景:65%
        resources["ThemeOnRailFaint"] = Solid("#D9FFFFFF");              // 左栏前景:85%

        // 滚动条:Fluent 的 ScrollBar 模板把轨道/滑块颜色写在资源键里(见 ScrollBar.xaml),
        // 所以改这些键就能连"槽"一起跟主题
        resources["ScrollBarThumbFill"] = Solid(theme.Muted);            // 静止滑块(少了它就不跟配色)
        resources["ScrollBarPanningThumbBackground"] = Solid(theme.Muted);
        resources["ScrollBarThumbFillPointerOver"] = Solid(theme.Primary);
        resources["ScrollBarThumbFillPressed"] = Solid(theme.PrimaryDark);
        resources["ScrollBarThumbFillDisabled"] = Solid(Alpha(theme.Muted, 0x66));
        resources["ScrollBarThumbBackgroundColor"] = Solid(theme.Primary);
        resources["ScrollBarTrackFill"] = Solid(Alpha(theme.Muted, 0x40));
        resources["ScrollBarTrackStroke"] = Solid(Alpha(theme.Muted, 0x66));
        resources["ScrollBarTrackFillPointerOver"] = Solid(Alpha(theme.Muted, 0x59));
        resources["ScrollBarTrackStrokePointerOver"] = Solid(Alpha(theme.Muted, 0x80));
        resources["ScrollBarBackground"] = Solid("#00000000");
        resources["ScrollBarBackgroundPointerOver"] = Solid(Alpha(theme.Muted, 0x26));

        Logger.Log(LogLevel.Info, $"[ZXMC] 配色已切换为 {theme.Name}");
    }

    /// <summary>半透明档的表面不透明度(50-100,默认 90):个性化滑杆调它。</summary>
    public static void ApplyAlpha(int percent, bool save = true)
    {
        SurfaceAlpha = Math.Clamp(percent, 50, 100);

        if (save)
        {
            ClientConfig.Set("alpha", SurfaceAlpha.ToString());
        }

        ApplySurface();
        Logger.Log(LogLevel.Info, $"[ZXMC] 半透明档不透明度已设为 {SurfaceAlpha}%");
    }

    /// <summary>
    /// 刷"带透明度的表面"资源 —— 两种档位的区别就在这里:
    ///
    /// <para><b>亚克力开</b>:按设计稿,<b>内容区不铺白底</b>,让窗口的亚克力模糊透出来
    /// (壁纸 / 桌面是糊的);卡片留 80% 白保证字看得清;侧边栏仍是主题色 80%。</para>
    ///
    /// <para><b>半透明(关)</b>:<b>只有侧边栏半透明</b>(不透明度 = 个性化滑杆),其它表面一律不透明,
    /// 免得内容被背景干扰。</para>
    ///
    /// <para><b>没有系统模糊时</b>(Linux 下的 Muffin / Mutter / Xfwm)亚克力档按半透明档那套画:
    /// 窗口是纯透明的,玻璃表面把后面的窗口原样透出来,字会叠在一起,所以只能让内容区不透明。</para>
    ///
    /// <para>换配色时也要再调一次,所以这里读 <see cref="Current"/>。</para>
    /// </summary>
    private static void ApplySurface()
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        var theme = Current;

        // 没有模糊就没有"毛玻璃",只剩全透 —— 这时候按半透明档画,保证能看
        var glass = GlassEnabled && SystemBlurAvailable;

        var percent = Math.Clamp(SurfaceAlpha, 50, 100);
        var railByte = (byte)(percent * 255 / 100);

        // 亚克力档:所有表面按"设计基准 × 滑杆比例"整体缩放 ——
        // 拖滑杆时是同一套基准一起 +/- ,不是每个面各自从一个死值加减。
        var factor = percent / 100.0;
        byte Scale(int baseAlpha) => (byte)Math.Clamp((int)Math.Round(baseAlpha * factor), 0, 255);

        if (glass)
        {
            resources["ThemeGlass"] = Solid(Alpha(theme.Primary, Scale(0xCC)));       // 侧边栏 基准 80%
            resources["ThemeGlassLight"] = Solid(Alpha("FFFFFF", Scale(0xE6)));      // 卡片   基准 90%
            resources["ThemePanel"] = Solid(Alpha("FFFFFF", Scale(0x5C)));           // 面板   基准 36%
            // 实心面板(聊天窗侧边抽屉):刻意不乘滑杆比例 —— 这是"实心"档,拖滑杆不该让它重新变透
            resources["ThemePanelSolid"] = Solid("#FFFFFFFF");                        // 实心面板 基准 100%
            resources["ThemePage"] = Solid(Alpha("FFFFFF", Scale(0x5C)));            // 设置页 基准 36%
            resources["ThemeContentVeil"] = Solid(Alpha("E9EFF3", Scale(0x66)));     // 内容磨砂 基准 40%
            resources["ThemeWindowVeil"] = Solid(Alpha("FFFFFF", Scale(0x99)));      // 入口窗口白幕 基准 60%
            // 设置页左侧选中项:与侧边栏同基准、同比例缩放,只是颜色为纯白
            resources["ThemeSubNavSelected"] = Solid(Alpha("FFFFFF", Scale(0xCC)));  // 选中项 基准 80%
            return;
        }

        // 半透明档:只有侧栏按滑杆透,其它表面一律不透明
        resources["ThemeGlass"] = Solid(Alpha(theme.Primary, railByte));
        resources["ThemeGlassLight"] = Solid(Alpha("FFFFFF", 0xFF));
        resources["ThemePanel"] = Solid(Alpha("FFFFFF", 0xFF));
        // 实心面板:两个分支都必须注册 —— 切档时若这个键缺失,DynamicResource 解析成 null,抽屉又透回消息列表
        resources["ThemePanelSolid"] = Solid("#FFFFFFFF");
        resources["ThemePage"] = Solid(Alpha("FFFFFF", 0xFF));
        resources["ThemeContentVeil"] = Solid("#99E9EFF3");
        resources["ThemeWindowVeil"] = Solid("#FFFFFFFF");
        // 非亚克力档保持纯白不透明;两个分支都注册,防冷启动或切档时 DynamicResource 解析成 null
        resources["ThemeSubNavSelected"] = Solid(Alpha("FFFFFF", 0xFF));
    }

    /// <summary>颜色字符串 → 画刷(换主题时统一走这里)。</summary>
    private static IBrush Solid(string argbHex) => new SolidColorBrush(Color.Parse(argbHex));

    /// <summary>给 6 位颜色加上透明度前缀(0x00-0xFF),得到 #AARRGGBB。</summary>
    private static string Alpha(string hex, byte alpha)
        => $"#{alpha:X2}{hex.TrimStart('#')}";
}
