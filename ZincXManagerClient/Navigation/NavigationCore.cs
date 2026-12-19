using System;  // 基础类型
using System.Collections.Generic;  // 返回栈用的 List

namespace ZincXManagerClient.Navigation;

/// <summary>界面快照：当前页面、设置页分区、左侧高亮的大类。</summary>
internal readonly record struct PageSnapshot(string Page, string Section, string NavLabel)
{
    /// <summary>主界面：点 Logo 后的状态，页面、分区、高亮全空。</summary>
    public static PageSnapshot Main => new("", "", "");
}

/// <summary>再次点击已选中大类按钮时的去向。</summary>
internal enum NavRepeatIntent
{
    /// <summary>未选中该大类：正常进入。</summary>
    Enter,

    /// <summary>已选中且停在二级页：退回该大类的一级页。</summary>
    BackToPick,

    /// <summary>已选中且停在本大类一级页：退回主界面。</summary>
    Home,
}

/// <summary>导航判定规则，不依赖 Avalonia。</summary>
internal static class NavigationRules
{
    /// <summary>控制台页面键（二级页）。</summary>
    public const string ConsolePage = "ad-console";

    /// <summary>设置页的页面键。</summary>
    public const string SettingsPage = "设置";

    /// <summary>进入设置页时默认落在的分区。</summary>
    public const string DefaultSection = "模式与数据源";

    /// <summary>是否二级页面：目前只有控制台。</summary>
    public static bool IsSecondLevel(string page) => page == ConsolePage;

    /// <summary>大类按钮点击意图：未选中=进入；已选中且停在本大类一级页=回主界面；已选中且停在二级页=回一级页。</summary>
    public static NavRepeatIntent IntentOfRepeat(bool activeNavClicked, string currentPage, string clickedLabel)
    {
        if (!activeNavClicked)
        {
            return NavRepeatIntent.Enter;
        }

        return currentPage == clickedLabel ? NavRepeatIntent.Home : NavRepeatIntent.BackToPick;
    }
}

/// <summary>返回栈：栈底最早、栈顶最近，只放非主界面。</summary>
internal sealed class NavigationHistory
{
    private readonly List<PageSnapshot> _items = [];  // 栈底最早、栈顶最近

    /// <summary>栈里快照数量。</summary>
    public int Count => _items.Count;

    /// <summary>压栈；主界面与和栈顶相同的快照不入栈。</summary>
    public void Push(PageSnapshot view)
    {
        if (view.Page.Length == 0)
        {
            return;
        }

        if (_items.Count > 0 && _items[^1] == view)
        {
            return;
        }

        _items.Add(view);
    }

    /// <summary>弹出栈顶；栈空返回 false。</summary>
    public bool TryPop(out PageSnapshot view)
    {
        if (_items.Count == 0)
        {
            view = default;
            return false;
        }

        view = _items[^1];
        _items.RemoveAt(_items.Count - 1);
        return true;
    }

    /// <summary>查看栈顶，调用前须保证栈非空。</summary>
    public PageSnapshot Peek() => _items[^1];

    /// <summary>清空返回栈。</summary>
    public void Clear() => _items.Clear();
}

/// <summary>页面切换与返回栈的唯一入口。</summary>
internal sealed class ViewNavigator
{
    private readonly NavigationHistory _history = new();

    /// <summary>返回栈深度。</summary>
    public int HistoryCount => _history.Count;

    /// <summary>左侧大类按钮点击：进入、回一级页或回主界面。</summary>
    public PageSnapshot ClickNav(PageSnapshot current, bool activeNav, string label)
    {
        switch (NavigationRules.IntentOfRepeat(activeNav, current.Page, label))
        {
            case NavRepeatIntent.Home:
                return Home();
            case NavRepeatIntent.BackToPick:
                // 二级页 → 该大类一级页：栈顶正好是它就直接弹出，历史不留重复
                if (_history.Count > 0 && _history.Peek().Page == label && _history.TryPop(out var back))
                {
                    return back;
                }

                return new PageSnapshot(label, label == NavigationRules.SettingsPage ? NavigationRules.DefaultSection : "", label);
        }

        _history.Push(current);
        return new PageSnapshot(label, label == NavigationRules.SettingsPage ? NavigationRules.DefaultSection : "", label);
    }

    /// <summary>打开指定页面（如控制台）：当前页压栈，高亮沿用当前大类。</summary>
    public PageSnapshot Open(PageSnapshot current, string page)
    {
        if (current.Page == page)
        {
            return current;
        }

        _history.Push(current);
        return new PageSnapshot(page, "", current.NavLabel);
    }

    /// <summary>返回上一级：先弹栈；栈空时二级页回其大类一级页，否则回主界面。</summary>
    public PageSnapshot Back(PageSnapshot current)
    {
        if (_history.TryPop(out var prev))
        {
            return prev;
        }

        if (current.Page.Length == 0)
        {
            return current;
        }

        if (NavigationRules.IsSecondLevel(current.Page) && current.NavLabel.Length > 0)
        {
            return new PageSnapshot(current.NavLabel, "", current.NavLabel);
        }

        _history.Clear();
        return PageSnapshot.Main;
    }

    /// <summary>回主界面并清空返回栈。</summary>
    public PageSnapshot Home()
    {
        _history.Clear();
        return PageSnapshot.Main;
    }

    /// <summary>清空返回栈（调试起点用）。</summary>
    public void Reset() => _history.Clear();
}
