using SideBySide.App.Commands;

namespace SideBySide.Scenarios.Tests;

/// <summary>두 창 사이 이동: 옮긴 폴더가 원래 자리에 남지 않는다.</summary>
public class MoveScenarios
{
    /// <summary>옮길 폴더의 하위 폴더를 다른 탭이 보고 있으면, 그 탭의 변경 감시가 폴더를 붙잡아 이동이 거부됐다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Folder_moves_even_when_a_tab_shows_its_subfolder(bool tabInTargetPane) => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        files.File(@"left\folder\sub\b.txt", "b");
        var sub = Path.Combine(left, "folder", "sub");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var vm = app.Vm;
        var pane = tabInTargetPane ? vm.Right : vm.Left;
        var main = pane.ActiveTab;
        pane.NewTab(sub, activate: true);
        var open = pane.ActiveTab;
        await AppHarness.WaitUntilAsync(() => open.Items.Any(i => i.Name == "b.txt"), "하위 폴더 탭 읽기");
        pane.ActiveTab = main;
        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.Items.Any(i => i.Name == "folder"), "목록");
        await app.SelectAsync(vm.Left, "folder");

        app.Execute(CommandIds.MoveToRight);

        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.Items.Count == 0 || app.Dialogs.Errors.Count > 0, "이동");
        Assert.Empty(app.Dialogs.Errors);
        Assert.False(Directory.Exists(Path.Combine(left, "folder")));
        Assert.True(File.Exists(Path.Combine(right, "folder", "sub", "b.txt")));

        // 실행 취소로 되돌아오면 그 탭도 다시 내용을 보여 주고 변경을 따라간다
        app.Execute(CommandIds.Undo);
        await AppHarness.WaitUntilAsync(() => File.Exists(Path.Combine(sub, "b.txt")), "실행 취소");
        pane.ActiveTab = open;
        await AppHarness.WaitUntilAsync(() => open.Items.Any(i => i.Name == "b.txt"), "되돌아온 탭");
        File.WriteAllText(Path.Combine(sub, "c.txt"), "c");
        await AppHarness.WaitUntilAsync(() => open.Items.Any(i => i.Name == "c.txt"), "변경 감시 다시 켜짐");
        Assert.Empty(app.Dialogs.Errors);
    });

    /// <summary>이동이 거부되면(다른 프로그램이 쓰는 중) 원본은 그대로이고, 보던 탭의 변경 감시도 계속된다.</summary>
    [Fact]
    public void Tab_keeps_watching_when_the_move_fails() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        var locked = files.File(@"left\folder\sub\b.txt", "b");
        var sub = Path.GetDirectoryName(locked)!;
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var vm = app.Vm;
        var main = vm.Left.ActiveTab;
        vm.Left.NewTab(sub, activate: true);
        var open = vm.Left.ActiveTab;
        await AppHarness.WaitUntilAsync(() => open.Items.Any(i => i.Name == "b.txt"), "하위 폴더 탭 읽기");
        vm.Left.ActiveTab = main;
        await AppHarness.WaitUntilAsync(() => main.Items.Any(i => i.Name == "folder"), "목록");
        await app.SelectAsync(vm.Left, "folder");

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            app.Execute(CommandIds.MoveToRight);
            await AppHarness.WaitUntilAsync(() => app.Dialogs.Errors.Count == 1, "이동 실패 안내");
        }

        Assert.True(File.Exists(locked));
        Assert.False(Directory.Exists(Path.Combine(right, "folder")));
        vm.Left.ActiveTab = open;
        File.WriteAllText(Path.Combine(sub, "c.txt"), "c");
        await AppHarness.WaitUntilAsync(() => open.Items.Any(i => i.Name == "c.txt"), "변경 감시 유지");
    });
}
