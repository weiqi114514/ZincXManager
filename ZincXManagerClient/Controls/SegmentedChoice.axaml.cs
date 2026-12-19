using System;  // EventArgs / Math 等基础类型
using System.Diagnostics;  // Stopwatch 计动画进度
using Avalonia;  // AvaloniaProperty / StyledProperty / VisualTreeAttachmentEventArgs
using Avalonia.Controls;  // UserControl / Button / Grid / ColumnDefinition / SizeChangedEventArgs
using Avalonia.Data;  // BindingMode
using Avalonia.Media;  // TranslateTransform
using Avalonia.Threading;  // DispatcherTimer 逐帧动画

namespace ZincXManagerClient.Controls;

/// <summary>分段选择控件：Options 用 | 分隔选项，高亮条在选中项下平滑滑动；外观与 OOBE 连接模式控件一致。</summary>
public partial class SegmentedChoice : UserControl
{
    /// <summary>选项文字，用 | 分隔；每项文字同时作为显示文案与 Tag。</summary>
    public static readonly StyledProperty<string> OptionsProperty =
        AvaloniaProperty.Register<SegmentedChoice, string>(nameof(Options), defaultValue: "");

    /// <summary>当前选中项的索引，默认 -1；默认双向绑定。</summary>
    public static readonly StyledProperty<int> SelectedIndexProperty =
        AvaloniaProperty.Register<SegmentedChoice, int>(nameof(SelectedIndex), defaultValue: -1,
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>每列宽度，默认 0；大于 0 用固定像素，0 或负值按可用宽度平分（高亮条同宽）。</summary>
    public static readonly StyledProperty<double> ItemWidthProperty =
        AvaloniaProperty.Register<SegmentedChoice, double>(nameof(ItemWidth), defaultValue: 0d);

    /// <summary>用户点击并完成切换时触发一次；绑定回填、初始化、外部赋值都不触发。</summary>
    public event EventHandler? SelectionChanged;

    private DispatcherTimer? _slideTimer;
    private int _optionCount;
    private int _pendingIndex = -1;
    private bool _committingClick;

    /// <summary>构造分段选择控件。</summary>
    public SegmentedChoice()
    {
        InitializeComponent();
    }

    /// <summary>选项文字，用 | 分隔。</summary>
    public string Options
    {
        get => GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    /// <summary>当前选中项的索引；仅用户点击提交时由控件写回，外部赋值只定位高亮。</summary>
    public int SelectedIndex
    {
        get => GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    /// <summary>每列宽度；0 或负值表示平分可用宽度。</summary>
    public double ItemWidth
    {
        get => GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    /// <summary>挂到界面树时定位高亮，并跟随轨道尺寸变化重算列宽。</summary>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Track.SizeChanged -= OnTrackSizeChanged;
        Track.SizeChanged += OnTrackSizeChanged;
        SnapHighlight(SelectedIndex);
    }

    /// <summary>脱离界面树时退订轨道尺寸事件并停掉滑动动画，避免卸载后回调再提交。</summary>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Track.SizeChanged -= OnTrackSizeChanged;
        StopSlide();
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>属性变化：Options 重建列，ItemWidth 更新列宽，SelectedIndex 只定位；点击提交时才触发 SelectionChanged。</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == OptionsProperty)
        {
            RebuildOptions();
        }
        else if (change.Property == ItemWidthProperty)
        {
            ApplyItemWidth();
        }
        else if (change.Property == SelectedIndexProperty)
        {
            // 绑定回填 / 初始化 / 外部赋值只定位；只有点击提交（_committingClick）才发事件
            SnapHighlight(SelectedIndex);
            if (_committingClick)
            {
                _committingClick = false;
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    /// <summary>按 Options 重建等宽列与分段按钮；Highlight 留在第一位垫在按钮下方。</summary>
    private void RebuildOptions()
    {
        StopSlide();
        Track.Children.Clear();
        Track.ColumnDefinitions.Clear();
        _optionCount = 0;

        Track.Children.Add(Highlight);

        var star = ItemWidth <= 0;
        var index = 0;
        foreach (var part in (Options ?? "").Split('|'))
        {
            var text = part.Trim();
            if (text.Length == 0)
            {
                continue;
            }

            Track.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = star ? new GridLength(1, GridUnitType.Star) : new GridLength(ItemWidth, GridUnitType.Pixel),
            });
            var button = new Button { Content = text, Tag = text };
            button.Classes.Add("mode");
            var column = index;
            button.Click += (_, _) => OnOptionClick(column);
            Grid.SetColumn(button, index);
            Track.Children.Add(button);
            index++;
        }

        _optionCount = index;
        SnapHighlight(SelectedIndex);
    }

    /// <summary>ItemWidth 变化时同步列宽（固定像素或星号平分）并直接定位。</summary>
    private void ApplyItemWidth()
    {
        var width = ItemWidth > 0
            ? new GridLength(ItemWidth, GridUnitType.Pixel)
            : new GridLength(1, GridUnitType.Star);
        foreach (var column in Track.ColumnDefinitions)
        {
            column.Width = width;
        }

        SnapHighlight(SelectedIndex);
    }

    /// <summary>轨道尺寸变化：星号平分模式下按新宽度重算高亮条并直接定位。</summary>
    private void OnTrackSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        SnapHighlight(SelectedIndex);
    }

    /// <summary>用户点击某一列：同项直接返回；否则从当前 X 滑到目标列，动画结束才提交索引并通知一次。</summary>
    private void OnOptionClick(int index)
    {
        if (index < 0 || index >= _optionCount)
        {
            return;
        }

        if (index == SelectedIndex)
        {
            // 动画途中点回当前已提交项：取消滑动，回到已提交项的位置
            if (_slideTimer is not null)
            {
                SnapHighlight(SelectedIndex);
            }

            return;
        }

        StopSlide();

        if (Highlight.RenderTransform is not TranslateTransform transform)
        {
            CommitClick(index);
            return;
        }

        var width = RefreshHighlightWidth();
        var from = transform.X;
        var to = width > 0 ? index * width : 0;

        // 距离为 0 时没有可播的动画，直接提交
        if (Math.Abs(to - from) < 0.01)
        {
            CommitClick(index);
            return;
        }

        _pendingIndex = index;

        // 手写补间而不是动画库：与 OOBE 一致，避免 AOT 下动画不生效
        var watch = Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _slideTimer = timer;
        timer.Tick += (_, _) =>
        {
            // 被新动画顶掉的旧计时器可能还有一次排队回调
            if (!ReferenceEquals(_slideTimer, timer))
            {
                timer.Stop();
                return;
            }

            var raw01 = Math.Min(1, watch.Elapsed.TotalMilliseconds / 180);
            var eased = EaseOutCubic(raw01);
            transform.X = from + (to - from) * eased;
            if (raw01 < 1)
            {
                return;
            }

            timer.Stop();
            _slideTimer = null;
            transform.X = to;

            var commit = _pendingIndex;
            _pendingIndex = -1;
            if (commit >= 0)
            {
                CommitClick(commit);
            }
        };
        timer.Start();
    }

    /// <summary>提交点击结果：只设索引，由属性回调定位并触发一次 SelectionChanged。</summary>
    private void CommitClick(int index)
    {
        _pendingIndex = -1;
        if (index == SelectedIndex)
        {
            SnapHighlight(SelectedIndex);
            return;
        }

        _committingClick = true;
        try
        {
            SelectedIndex = index;
        }
        finally
        {
            _committingClick = false;
        }
    }

    /// <summary>直接定位高亮条到第 index 列并停止正在进行的滑动动画；index 小于 0 或宽度无效时隐藏高亮。</summary>
    private void SnapHighlight(int index)
    {
        StopSlide();
        if (Highlight.RenderTransform is not TranslateTransform transform)
        {
            return;
        }

        var width = RefreshHighlightWidth();
        if (index < 0 || _optionCount <= 0 || width <= 0)
        {
            // 默认 -1 表示未预选任何项，此时不显示高亮条
            transform.X = 0;
            Highlight.IsVisible = false;
            return;
        }

        var safeIndex = Math.Clamp(index, 0, _optionCount - 1);
        Highlight.IsVisible = true;
        transform.X = safeIndex * width;
    }

    /// <summary>按固定宽度或轨道平分算出单列宽，写入高亮条宽度；宽度无效时隐藏高亮条。</summary>
    private double RefreshHighlightWidth()
    {
        var width = 0d;
        if (_optionCount > 0)
        {
            if (ItemWidth > 0)
            {
                width = ItemWidth;
            }
            else
            {
                var trackWidth = Track.Bounds.Width;
                if (!double.IsNaN(trackWidth) && !double.IsInfinity(trackWidth) && trackWidth > 0)
                {
                    width = trackWidth / _optionCount;
                }
            }
        }

        Highlight.Width = width;
        Highlight.IsVisible = width > 0;
        return width;
    }

    /// <summary>停掉正在进行的滑动动画并清掉待提交索引。</summary>
    private void StopSlide()
    {
        _slideTimer?.Stop();
        _slideTimer = null;
        _pendingIndex = -1;
    }

    /// <summary>缓出曲线：开头快、结尾慢。</summary>
    private static double EaseOutCubic(double t) => 1 - Math.Pow(1 - t, 3);
}
