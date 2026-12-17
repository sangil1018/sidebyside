using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SideBySide.Core.Settings;

namespace SideBySide.Scenarios.Tests;

/// <summary>탭 순서 바꾸기(끌기)와 탭 표시줄 위치.</summary>
public class TabScenarios
{
    /// <summary>탭을 끌어 순서를 바꾸면 활성 탭은 그대로이고, 바뀐 순서가 저장된다.</summary>
    [Fact]
    public void Moving_a_tab_reorders_and_keeps_active_tab() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var a = files.Dir("a");
        var b = files.Dir("b");
        var c = files.Dir("c");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.Left.Tabs = [a, b, c];
            s.Left.ActiveTab = 1;
        });
        var pane = app.Vm.Left;
        var tabA = pane.Tabs[0];
        var tabB = pane.Tabs[1];

        pane.MoveTab(tabA, 2);

        Assert.Equal([b, c, a], pane.Tabs.Select(t => t.Path));
        Assert.Same(tabB, pane.ActiveTab);
        Assert.True(tabB.IsActive);
        Assert.Equal([b, c, a], pane.SaveState().Tabs);
        Assert.Equal(0, pane.SaveState().ActiveTab);

        // 범위를 벗어난 위치는 끝으로, 같은 자리는 그대로
        pane.MoveTab(tabB, 99);
        Assert.Equal([c, a, b], pane.Tabs.Select(t => t.Path));
        pane.MoveTab(tabB, 2);
        Assert.Equal([c, a, b], pane.Tabs.Select(t => t.Path));
    });

    /// <summary>탭 표시줄 위치(위·왼쪽·오른쪽)는 두 창에 함께 적용되고 설정에 저장된다.</summary>
    [Fact]
    public void Tab_placement_applies_to_both_panes_and_is_saved() => UiThread.Run(async () =>
    {
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.TabPlacement = TabPlacement.Left;
        });
        var vm = app.Vm;
        Assert.Equal(TabPlacement.Left, vm.Left.TabPlacement);
        Assert.Equal(TabPlacement.Left, vm.Right.TabPlacement);
        Assert.Equal(Dock.Left, app.Window.LeftPane.TabBarDock);

        vm.TabPlacement = TabPlacement.Right;
        Assert.Equal(TabPlacement.Right, vm.Right.TabPlacement);
        await AppHarness.WaitUntilAsync(() => app.Window.RightPane.TabBarDock == Dock.Right, "오른쪽 탭 표시줄");

        vm.TabPlacement = TabPlacement.Top;
        await AppHarness.WaitUntilAsync(() => app.Window.LeftPane.TabBarDock == Dock.Top, "위쪽 탭 표시줄");

        vm.TabPlacement = TabPlacement.Right;
        vm.SaveState();
        Assert.Equal(TabPlacement.Right, app.Services.GetRequiredService<AppSettings>().TabPlacement);
    });
}
