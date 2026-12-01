using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SideBySide.App.Commands;
using SideBySide.App.ViewModels;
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

        // 다음/이전 Space는 ego 브라우저와 같은 Alt+S / Alt+Shift+S (Ctrl 없는 Alt 조합은 AltGr와 겹치지 않아 감싸지 않는다)
        var next = bindings.Single(k => k.Key == Key.S && k.Modifiers == ModifierKeys.Alt);
        Assert.Same(app.Vm.Commands[CommandIds.NextSpace], next.Command);
        var prev = bindings.Single(k => k.Key == Key.S && k.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift));
        Assert.Same(app.Vm.Commands[CommandIds.PrevSpace], prev.Command);
    });

    /// <summary>떠난 Space의 탭은 감시를 멈춘 채 보관되고, 최근 몇 개만 남는다.</summary>
    [Fact]
    public void Parked_tabs_are_suspended_and_capped() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var spaces = Enumerable.Range(1, 5)
            .Select(n => new Space { Name = "s" + n, Left = new PaneState { Tabs = [files.Dir("d" + n)] } })
            .ToList();

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = spaces;
            s.ActiveSpaceId = spaces[0].Id;
        });
        var vm = app.Vm;
        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.HasLoaded, "첫 탭 읽기");
        var firstTab = vm.Left.ActiveTab;

        app.Execute(CommandIds.SwitchSpace(2));
        Assert.True(firstTab.IsSuspended);
        Assert.False(firstTab.IsDisposed);

        for (var n = 3; n <= 5; n++) app.Execute(CommandIds.SwitchSpace(n));
        Assert.Equal(MainViewModel.MaxParkedSpaces, vm.ParkedSpaceCount);
        Assert.True(firstTab.IsDisposed); // 가장 오래 떠나 있던 Space의 탭은 해제

        app.Execute(CommandIds.SwitchSpace(4));
        Assert.False(vm.Left.ActiveTab.IsSuspended);

        // 보관 중인 Space를 지우면 그 탭도 해제된다
        app.Execute(CommandIds.SwitchSpace(3));
        var parkedFourth = vm.Spaces.Single(i => i.Name == "s4");
        app.Execute(CommandIds.SwitchSpace(4));
        var tabOfFour = vm.Left.ActiveTab;
        app.Execute(CommandIds.SwitchSpace(5));
        app.Dialogs.ConfirmAnswer = true;
        vm.DeleteSpace(parkedFourth);
        Assert.True(tabOfFour.IsDisposed);
        Assert.DoesNotContain(parkedFourth, vm.Spaces);

        // 해제된 Space로 돌아가면 저장된 경로로 탭을 다시 만든다
        app.Execute(CommandIds.SwitchSpace(1));
        Assert.NotSame(firstTab, vm.Left.ActiveTab);
        Assert.Equal(spaces[0].Left.Tabs[0], vm.Left.ActiveTab.Path);
        await AppHarness.AssertResponsiveAsync("보관 탭 정리 후");
    });

    /// <summary>탐색기 등에서 폴더를 열어도 두 창·비교 Space를 덮어쓰지 않는다.</summary>
    [Fact]
    public void External_open_does_not_overwrite_compare_space() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var l = files.Dir("l");
        var r = files.Dir("r");
        var opened = files.Dir("opened");
        var compare = new Space { Name = "cmp", Layout = SpaceLayout.Compare, Left = new PaneState { Tabs = [l] }, Right = new PaneState { Tabs = [r] } };

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = [compare];
            s.ActiveSpaceId = compare.Id;
        }, [opened]);
        var vm = app.Vm;

        Assert.NotEqual("cmp", vm.ActiveSpace.Name);
        Assert.False(vm.IsDualPane);
        Assert.Equal(opened, vm.Left.ActiveTab.Path);
        var kept = vm.Spaces.Single(i => i.Name == "cmp").Model;
        Assert.Equal(SpaceLayout.Compare, kept.Layout);
        Assert.Equal(l, Assert.Single(kept.Left.Tabs));
        Assert.Equal(r, Assert.Single(kept.Right.Tabs));
    });

    /// <summary>폴더 두 개를 비교로 열면 같은 쌍의 비교 Space를 다시 쓰거나 새로 만들고, 지금 Space는 그대로 둔다.</summary>
    [Fact]
    public void External_compare_uses_its_own_space() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var a = files.Dir("a");
        var b = files.Dir("b");
        var home = files.Dir("home");
        var browse = new Space { Name = "browse", Layout = SpaceLayout.Dual, Left = new PaneState { Tabs = [home] }, Right = new PaneState { Tabs = [home] } };

        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = [browse];
            s.ActiveSpaceId = browse.Id;
        }, [a, b]);
        var vm = app.Vm;

        Assert.Equal(2, vm.Spaces.Count);
        Assert.Equal("a ↔ b", vm.ActiveSpace.Name);
        Assert.True(vm.IsCompareMode);
        await AppHarness.WaitUntilAsync(() => vm.Compare.IsActive && !vm.Compare.IsRunning, "비교 시작");
        var kept = vm.Spaces.Single(i => i.Name == "browse").Model;
        Assert.Equal(SpaceLayout.Dual, kept.Layout);
        Assert.Equal(home, Assert.Single(kept.Left.Tabs));
    });

    [Fact]
    public void Space_order_can_be_changed_by_drop_index() => UiThread.Run(async () =>
    {
        var spaces = new List<Space> { new() { Name = "a" }, new() { Name = "b" }, new() { Name = "c" } };
        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = spaces;
            s.ActiveSpaceId = spaces[0].Id;
        });
        var vm = app.Vm;

        vm.MoveSpaceTo(vm.Spaces[2], 0);
        Assert.Equal(new[] { "c", "a", "b" }, vm.Spaces.Select(i => i.Name));
        var saved = new JsonSettingsStore(AppPaths.SettingsFile).Load();
        Assert.Equal(new[] { "c", "a", "b" }, saved.Spaces.Select(i => i.Name));
    });

    [Fact]
    public void Failed_save_is_reported_not_thrown() => UiThread.Run(async () =>
    {
        var spaces = new List<Space> { new() { Name = "a" }, new() { Name = "b" } };
        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = spaces;
            s.ActiveSpaceId = spaces[0].Id;
        });
        var vm = app.Vm;
        var file = AppPaths.SettingsFile;
        File.SetAttributes(file, FileAttributes.ReadOnly);
        try
        {
            app.Execute(CommandIds.SwitchSpace(2));
            Assert.Equal("b", vm.ActiveSpace.Name);
            Assert.Contains("설정을 저장하지 못했습니다", vm.Notice);
        }
        finally
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
    });

    /// <summary>환경설정에는 번호 전환이 한 줄로 보이고, 그 줄의 수정 키가 1~9 모두에 적용된다.</summary>
    [Fact]
    public void Space_number_shortcuts_are_one_setting()
    {
        var visible = CommandRegistry.Defaults.Where(d => CommandIds.IsSwitchSpace(d.Id) && !d.HiddenInSettings).ToList();
        Assert.Equal(CommandIds.SwitchSpaceGroup, Assert.Single(visible).Id);
        Assert.Equal("Ctrl+Alt+1~9", CommandRegistry.DisplayGesture(visible[0]));

        var composed = CommandRegistry.Compose(new Dictionary<string, string> { [CommandIds.SwitchSpaceGroup] = "Ctrl+Shift+D1" });
        var five = composed.Single(d => d.Id == CommandIds.SwitchSpace(5));
        Assert.Equal(Key.D5, five.Key);
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, five.Modifiers);

        var cleared = CommandRegistry.Compose(new Dictionary<string, string> { [CommandIds.SwitchSpaceGroup] = string.Empty });
        Assert.All(cleared.Where(d => CommandIds.IsSwitchSpace(d.Id)), d => Assert.Equal(Key.None, d.Key));

        // 숫자별 개별 지정은 무시된다 (묶음 규칙만)
        var single = CommandRegistry.Compose(new Dictionary<string, string> { [CommandIds.SwitchSpace(3)] = "Ctrl+Q" });
        Assert.Equal(Key.D3, single.Single(d => d.Id == CommandIds.SwitchSpace(3)).Key);
        Assert.False(CommandIds.IsSwitchSpace("SwitchSpace10"));
        Assert.False(CommandIds.IsSwitchSpace("NewSpace"));
    }

    /// <summary>Alt+S: Alt+Tab처럼 최근 순서 목록을 열고 S로 넘긴 뒤 Alt를 놓으면 전환. 짧게 한 번이면 직전 Space.</summary>
    [Fact]
    public void Alt_s_switcher_works_like_alt_tab() => UiThread.Run(async () =>
    {
        var spaces = new List<Space> { new() { Name = "a" }, new() { Name = "b" }, new() { Name = "c" } };
        using var app = await AppHarness.StartAsync(s =>
        {
            s.Spaces = spaces;
            s.ActiveSpaceId = spaces[0].Id;
        });
        var vm = app.Vm;
        var held = ModifierKeys.Alt;
        vm.HeldModifiers = () => held;

        // Alt를 누른 채 S: 목록이 열리고 두 번째(최근 순서) 항목이 골라진다
        app.Execute(CommandIds.NextSpace);
        Assert.True(vm.IsSwitcherOpen);
        Assert.Equal(Visibility.Visible, app.Window.SpaceSwitcher.Visibility);
        Assert.Equal(new[] { "a", "b", "c" }, vm.SwitcherItems.Select(i => i.Name));
        Assert.Equal("b", vm.SwitcherSelection?.Name);
        Assert.True(vm.SwitcherSelection!.IsSwitcherSelected);
        Assert.Equal("a", vm.ActiveSpace.Name); // 아직 전환하지 않는다

        // 목록이 열린 동안 S는 창이 받아 다음 항목으로
        RaiseKey(app, Keyboard.PreviewKeyDownEvent, Key.S);
        Assert.Equal("c", vm.SwitcherSelection?.Name);

        // Alt를 놓으면 전환
        held = ModifierKeys.None;
        RaiseKey(app, Keyboard.PreviewKeyUpEvent, Key.LeftAlt);
        Assert.False(vm.IsSwitcherOpen);
        Assert.Equal(Visibility.Collapsed, app.Window.SpaceSwitcher.Visibility);
        Assert.Equal("c", vm.ActiveSpace.Name);

        // 최근 순서: c, a, b → Alt+S 한 번 짧게 = 직전 Space(a)
        held = ModifierKeys.Alt;
        app.Execute(CommandIds.NextSpace);
        Assert.Equal(new[] { "c", "a", "b" }, vm.SwitcherItems.Select(i => i.Name));
        held = ModifierKeys.None;
        RaiseKey(app, Keyboard.PreviewKeyUpEvent, Key.LeftAlt);
        Assert.Equal("a", vm.ActiveSpace.Name);

        // Alt+Shift+S는 거꾸로 (가장 오래된 쪽부터), Esc는 전환 없이 닫기
        held = ModifierKeys.Alt | ModifierKeys.Shift;
        app.Execute(CommandIds.PrevSpace);
        Assert.Equal("b", vm.SwitcherSelection?.Name);
        RaiseKey(app, Keyboard.PreviewKeyDownEvent, Key.Escape);
        Assert.False(vm.IsSwitcherOpen);
        Assert.Equal("a", vm.ActiveSpace.Name);

        // 수정 키 없이 실행(메뉴 등)하면 목록 없이 바로 직전 Space
        held = ModifierKeys.None;
        app.Execute(CommandIds.NextSpace);
        Assert.False(vm.IsSwitcherOpen);
        Assert.Equal("c", vm.ActiveSpace.Name);

        // 목록이 열린 동안 다른 키는 파일 목록 등에 가지 않는다
        held = ModifierKeys.Alt;
        app.Execute(CommandIds.NextSpace);
        var other = RaiseKey(app, Keyboard.PreviewKeyDownEvent, Key.Delete);
        Assert.True(other.Handled);
        RaiseKey(app, Keyboard.PreviewKeyDownEvent, Key.Enter);
        Assert.False(vm.IsSwitcherOpen);
        Assert.Equal("a", vm.ActiveSpace.Name);
        await AppHarness.AssertResponsiveAsync("Space 전환 목록 후");
    });

    [Fact]
    public void Alt_s_does_nothing_with_one_space() => UiThread.Run(async () =>
    {
        using var app = await AppHarness.StartAsync();
        app.Vm.HeldModifiers = () => ModifierKeys.Alt;
        Assert.False(app.CanExecute(CommandIds.NextSpace));
        app.Vm.StepSpace(1);
        Assert.False(app.Vm.IsSwitcherOpen);
    });

    private static KeyEventArgs RaiseKey(AppHarness app, RoutedEvent routedEvent, Key key)
    {
        var source = PresentationSource.FromVisual(app.Window) ?? throw new InvalidOperationException("창 표시 원본 없음");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = routedEvent };
        app.Window.RaiseEvent(args);
        return args;
    }
}
