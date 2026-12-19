using System;  // Action:回主界面事件
using System.Linq;  // FirstOrDefault 查找当前高亮大类
using ZincXManagerClient.Models;  // NavItem 左侧导航项
using ZincXManagerClient.Navigation;  // 导航规则 / 返回栈
using ZincXManagerShared.Logging;  // 客户端日志

namespace ZincXManagerClient.ViewModels;

public partial class MainViewModel
{
    private readonly ViewNavigator _navigator = new();  // 返回栈唯一持有者

    /// <summary>落到主界面时触发。已在主界面再回主界面(CurrentPage 仍是空串、属性不通知)也会触发,供窗口收起消息面板展开态。</summary>
    public event Action? HomeLanded;

    /// <summary>取当前界面快照：页面、设置分区、左侧高亮大类。</summary>
    private PageSnapshot CurrentSnapshot()
    {
        var active = NavItems.FirstOrDefault(n => n.IsSelected);
        return new PageSnapshot(
            CurrentPage,
            CurrentPage == NavigationRules.SettingsPage ? Settings.CurrentSection : "",
            active?.Label ?? "");
    }

    /// <summary>把快照写回界面状态，不碰返回栈。</summary>
    private void ApplyView(PageSnapshot view)
    {
        foreach (var nav in NavItems)
        {
            nav.IsSelected = view.NavLabel.Length > 0 && nav.Label == view.NavLabel;
        }

        // 回主界面(高亮为空)时不动状态栏文字，与原点 Logo 的行为一致
        if (view.NavLabel.Length > 0)
        {
            StatusText = view.NavLabel;
        }

        CurrentPage = view.Page;

        if (view.Page == NavigationRules.SettingsPage)
        {
            Settings.ShowSection(view.Section.Length > 0 ? view.Section : NavigationRules.DefaultSection);
        }

        // 显式事件而不是靠 CurrentPage 的 PropertyChanged:主界面再回主界面时属性值没变,通知会被判等吞掉
        if (view.Page.Length == 0)
        {
            HomeLanded?.Invoke();
        }
    }

    /// <summary>点左侧大类按钮：未选中则进入；已选中时一级页回主界面、二级页回该大类一级页。</summary>
    public void ClickNavItem(NavItem item)
    {
        var current = CurrentSnapshot();
        var active = NavItems.FirstOrDefault(n => n.IsSelected);
        // 两个名字故意分开:导航器要的是「所点大类已选中」,日志要的是它的反面「首次进入」
        // 落点页名可能就等于大类名(回退到该大类一级页时),不能拿页名判断是否首次进入
        var alreadySelected = ReferenceEquals(active, item);
        var entering = !alreadySelected;
        var next = _navigator.ClickNav(current, alreadySelected, item.Label);
        ApplyView(next);

        // 只有首次进入所点大类才记「切换页面」;回退按实际落点记,口径与 ESC 返回 / 回主界面一致
        if (entering)
        {
            Logger.Log(LogLevel.Info, "[ZXMC] 切换页面:" + item.Label);
        }
        else if (next.Page.Length == 0)
        {
            LogHomeLanding(current);
        }
        else
        {
            LogBackLanding(next);
        }
    }

    /// <summary>打开子页面(如控制台)：当前界面压栈，高亮沿用当前大类。</summary>
    public void NavigateTo(string page)
    {
        ApplyView(_navigator.Open(CurrentSnapshot(), page));
    }

    /// <summary>返回上一级；已是主界面或没有变化时返回 false。</summary>
    public bool GoBackOne()
    {
        var current = CurrentSnapshot();
        var next = _navigator.Back(current);
        if (next == current)
        {
            return false;
        }

        ApplyView(next);
        LogBackLanding(next);
        return true;
    }

    /// <summary>回主界面并清空返回栈。</summary>
    public void GoHome()
    {
        var current = CurrentSnapshot();
        ApplyView(_navigator.Home());
        LogHomeLanding(current);
    }

    /// <summary>记「返回上一级」日志,落点是主界面时写「主界面」。</summary>
    private static void LogBackLanding(PageSnapshot next)
        => Logger.Log(LogLevel.Info, "[ZXMC] 返回:" + (next.Page.Length > 0 ? next.Page : "主界面"));

    /// <summary>记「返回主界面」日志;本来就在主界面时没有发生导航,不记。</summary>
    private static void LogHomeLanding(PageSnapshot from)
    {
        if (from.Page.Length > 0)
        {
            Logger.Log(LogLevel.Info, "[ZXMC] 返回主界面");
        }
    }

    /// <summary>调试起点：直接落在指定页面与设置分区，返回栈清空。</summary>
    public void ApplyStartView(string page, string section)
    {
        _navigator.Reset();
        CurrentPage = page;
        Settings.ShowSection(section.Length > 0 ? section : NavigationRules.DefaultSection);
    }
}
