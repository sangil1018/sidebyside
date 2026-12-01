using System.Windows.Controls;
using System.Windows.Input;
using SideBySide.App.Commands;
using SideBySide.Core;
using SideBySide.Core.Settings;
using SideBySide.Core.Spaces;

namespace SideBySide.Scenarios.Tests;

/// <summary>Space(작업 공간) 전환: 창 구성·탭·비교 상태가 Space마다 따로 유지되는지.</summary>
public class SpaceScenarios
{
    [Fact]
    public void Switching_spaces_restores_layout_and_keeps_tabs() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var a = files.Dir("a");
        var b = files.Dir("b");
        var c = files.Dir("c");
        var work = new Space { Name = "work", Layout = SpaceLayout.Dual, Left = new PaneState { Tabs = [a] }, Right = new PaneState { Tabs = [b] } };
        var single = new Space { Name = "single", Layout = SpaceLayout.Single, Left = new PaneState { Tabs = [c] } };

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = [work, single];
            s.ActiveSpaceId = work.Id;
        });
        var vm = app.Vm;
        Assert.Equal("work", vm.ActiveSpace.Name);
        Assert.True(vm.IsDualPane);
        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.HasLoaded && vm.Right.ActiveTab.HasLoaded, "work 탭 읽기");

        // work에서 탭을 하나 더 연 뒤 다른 Space로 갔다가 돌아온다
        app.Execute(CommandIds.NewTab);
        var leftTabs = vm.Left.Tabs.ToList();
        Assert.Equal(2, leftTabs.Count);

        app.Execute(CommandIds.SwitchSpace(2));
        Assert.Equal("single", vm.ActiveSpace.Name);
        Assert.False(vm.IsDualPane);
        Assert.Equal(c, vm.Left.ActiveTab.Path);
        Assert.Single(vm.Left.Tabs);

        // 떠날 때 기록된 work 상태는 바로 설정 파일에 남는다
        var saved = new JsonSettingsStore(AppPaths.SettingsFile).Load();
        Assert.Equal(single.Id, saved.ActiveSpaceId);
        Assert.Equal(2, saved.Spaces.Single(s => s.Id == work.Id).Left.Tabs.Count);

        app.Execute(CommandIds.SwitchSpace(1));
        Assert.Equal("work", vm.ActiveSpace.Name);
        Assert.True(vm.IsDualPane);
        Assert.Equal(leftTabs, vm.Left.Tabs); // 같은 탭 객체 (기록·정렬·선택 유지)
        Assert.Equal(b, vm.Right.ActiveTab.Path);
        await AppHarness.AssertResponsiveAsync("Space 전환 후");
        Assert.Empty(app.Dialogs.Errors);
    });

    [Fact]
    public void Compare_space_starts_and_stops_comparison() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var home = files.Dir("home");
        var l = files.Dir("l");
        var r = files.Dir("r");
        files.File(@"l\only-left.txt");
        files.File(@"r\only-right.txt");
        var browse = new Space { Name = "browse", Layout = SpaceLayout.Single, Left = new PaneState { Tabs = [home] } };
        var compare = new Space
        {
            Name = "compare",
            Layout = SpaceLayout.Compare,
            Left = new PaneState { Tabs = [l] },
            Right = new PaneState { Tabs = [r] },
            ShowDifferencesOnly = true,
        };

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = [browse, compare];
            s.ActiveSpaceId = browse.Id;
        });
        var vm = app.Vm;
        Assert.False(vm.IsCompareMode);

        app.Execute(CommandIds.NextSpace);
        Assert.True(vm.IsCompareMode);
        Assert.True(vm.Compare.ShowDifferencesOnly);
        await AppHarness.WaitUntilAsync(() => vm.Compare.IsActive && !vm.Compare.IsRunning
                                               && vm.Left.ActiveTab.Items.Any(i => i.Name == "only-left.txt")
                                               && vm.Right.ActiveTab.Items.Any(i => i.Name == "only-right.txt"), "비교 Space 비교 결과");

        app.Execute(CommandIds.PrevSpace);
        Assert.False(vm.IsCompareMode);
        Assert.False(vm.IsDualPane);
        Assert.False(vm.Compare.IsActive);
        Assert.False(vm.Compare.ShowDifferencesOnly);
        Assert.Equal(home, vm.Left.ActiveTab.Path);
        await AppHarness.AssertResponsiveAsync("비교 Space에서 나온 뒤");
    });

    [Fact]
    public void New_space_and_delete_keep_at_least_one() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var start = files.Dir("start");

        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.Left.Tabs = [start];
        });
        var vm = app.Vm;

        // Space가 없던 설정은 현재 상태로 "기본" Space 하나가 생긴다
        var first = Assert.Single(vm.Spaces);
        Assert.Equal(SpaceLayout.Dual, first.Model.Layout);
        Assert.False(app.CanExecute(CommandIds.DeleteSpace));

        app.Dialogs.PromptAnswer = "new work";
        app.Execute(CommandIds.NewSpace);
        Assert.Equal(2, vm.Spaces.Count);
        Assert.Equal("new work", vm.ActiveSpace.Name);
        Assert.False(vm.IsDualPane);
        Assert.Equal(start, vm.Left.ActiveTab.Path);
        Assert.True(app.CanExecute(CommandIds.DeleteSpace));

        app.Dialogs.ConfirmAnswer = true;
        app.Execute(CommandIds.DeleteSpace);
        Assert.Same(first, Assert.Single(vm.Spaces));
        Assert.Same(first, vm.ActiveSpace);
        Assert.True(vm.IsDualPane);

        vm.DeleteSpace(first);
        Assert.Single(vm.Spaces);
        Assert.Single(app.Dialogs.Errors);
        await AppHarness.AssertResponsiveAsync("Space 추가·삭제 후");
    });

    /// <summary>창이 여러 개일 때: 다른 창이 만든 Space를 이 창이 저장하면서 지우지 않는다.</summary>
    [Fact]
    public void Saving_keeps_space_added_by_another_window() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var a = files.Dir("a");
        var b = files.Dir("b");
        var first = new Space { Name = "first", Left = new PaneState { Tabs = [a] } };
        var second = new Space { Name = "second", Left = new PaneState { Tabs = [b] } };

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = [first, second];
            s.ActiveSpaceId = first.Id;
        });
        var vm = app.Vm;

        // 다른 창이 설정 파일에 Space를 하나 더 저장했다
        var store = new JsonSettingsStore(AppPaths.SettingsFile);
        var disk = store.Load();
        var fromOther = new Space { Name = "from other window", Left = new PaneState { Tabs = [a] } };
        disk.Spaces.Add(fromOther);
        store.Save(disk);

        app.Execute(CommandIds.SwitchSpace(2));

        Assert.Contains(vm.Spaces, i => i.Id == fromOther.Id);
        Assert.Equal("second", vm.ActiveSpace.Name);
        var saved = store.Load();
        Assert.Equal(new[] { first.Id, second.Id, fromOther.Id }, saved.Spaces.Select(s => s.Id));
        Assert.Equal(second.Id, saved.ActiveSpaceId);
    });

    /// <summary>AltGr(= Ctrl+Alt)로 글자를 치는 자판에서 입력란 타이핑을 Space 단축키가 가로채지 않는다.</summary>
    [Fact]
    public void Ctrl_alt_shortcuts_yield_to_text_input() => UiThread.Run(async () =>
    {
        using var app = await AppHarness.StartAsync();

        Assert.True(CommandHost.IsTextInput(new TextBox()));
        Assert.True(CommandHost.IsTextInput(new PasswordBox()));
        Assert.True(CommandHost.IsTextInput(new ComboBox { IsEditable = true }));
        Assert.False(CommandHost.IsTextInput(new ComboBox()));
        Assert.False(CommandHost.IsTextInput(new Button()));
        Assert.False(CommandHost.IsTextInput(null));

        var bindings = app.Window.InputBindings.OfType<KeyBinding>().ToList();
        var switchFirst = bindings.Single(k => k.Key == Key.D1 && k.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt));
        Assert.IsType<CommandHost.TextInputGuard>(switchFirst.Command);
        var toggleDual = bindings.Single(k => k.Key == Key.D && k.Modifiers == ModifierKeys.Control);
        Assert.IsNotType<CommandHost.TextInputGuard>(toggleDual.Command); // Ctrl만 쓰는 단축키는 그대로
    });
}
