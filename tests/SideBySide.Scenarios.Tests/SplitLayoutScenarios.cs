using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using System.Windows.Input;
using SideBySide.App.Commands;
using SideBySide.App.Infrastructure;
using SideBySide.Core.Diff;
using SideBySide.Core.Settings;

namespace SideBySide.Scenarios.Tests;

/// <summary>두 창 가로(좌우) / 세로(위아래) 배치 시나리오.</summary>
public class SplitLayoutScenarios
{
    [Fact]
    public void Vertical_mode_stacks_panes_and_switches_back() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var vm = app.Vm;

        // 처음엔 가로 모드: 오른쪽 창이 왼쪽 창 오른편에 같은 높이로
        Assert.True(vm.IsHorizontalDual);
        Assert.False(vm.IsVerticalDual);
        AssertSideBySide(app);

        // Ctrl+Shift+L → 세로 모드: 왼쪽 창이 위, 오른쪽 창이 아래에 같은 너비로
        app.Execute(CommandIds.ToggleSplitOrientation);
        Assert.True(vm.IsVerticalDual);
        Assert.False(vm.IsHorizontalDual);
        AssertStacked(app);

        // 저장하면 설정에 남는다
        vm.SaveState();
        Assert.True(app.Services.GetRequiredService<AppSettings>().VerticalSplit);

        // 제목 표시줄 "가로" 단추 → 다시 좌우
        vm.IsHorizontalDual = true;
        Assert.False(vm.IsVerticalSplit);
        AssertSideBySide(app);
        Assert.Empty(app.Dialogs.Errors);
    });

    [Fact]
    public void Vertical_button_opens_second_pane_from_single_and_single_hides_it() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = false;
            s.Left.Tabs = [left];
            s.Right.Tabs = [left];
        });
        var vm = app.Vm;
        Assert.False(vm.IsHorizontalDual || vm.IsVerticalDual);
        app.Window.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, app.Window.RightPane.Visibility);

        // 한 창에서 "세로" → 두 창이 위아래로 열린다
        vm.IsVerticalDual = true;
        Assert.True(vm.IsDualPane);
        AssertStacked(app);

        // 한 창으로 돌아가면 아래 창이 사라지고 위 창이 전체를 쓴다
        vm.IsDualPane = false;
        app.Window.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, app.Window.RightPane.Visibility);
        var panes = (FrameworkElement)app.Window.LeftPane.Parent;
        Assert.Equal(panes.ActualHeight, app.Window.LeftPane.ActualHeight, 1);
        Assert.Equal(panes.ActualWidth, app.Window.LeftPane.ActualWidth, 1);

        // Ctrl+D로 다시 켜면 마지막 배치(세로)를 쓴다
        app.Execute(CommandIds.ToggleDualPane);
        Assert.True(vm.IsVerticalDual);
        AssertStacked(app);
    });

    [Fact]
    public void Starts_in_vertical_mode_from_saved_setting() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.VerticalSplit = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        Assert.True(app.Vm.IsVerticalDual);
        AssertStacked(app);
    });

    /// <summary>한 창에서 파일 비교 중 "세로"를 눌렀다가 저장 질문을 취소하면 배치·창 구성이 그대로여야 한다.</summary>
    [Fact]
    public void Cancelling_diff_close_keeps_single_pane_and_orientation() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var dir = files.Dir("one");
        files.File(@"one\a.txt", "1\n2\n3\n");
        files.File(@"one\b.txt", "1\nX\n3\n");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = false;
            s.Left.Tabs = [dir];
        });
        var vm = app.Vm;
        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.Items.Count(i => i.Name.EndsWith(".txt")) == 2, "목록");
        await app.SelectAsync(vm.Left, "a.txt", "b.txt");
        app.Execute(CommandIds.CompareSelectedFiles);
        await AppHarness.WaitUntilAsync(() => vm.ActiveDiff is { Summary.Length: > 0 }, "파일 비교 열림");
        vm.ActiveDiff!.ApplyAll(DiffSide.Right);
        Assert.True(vm.ActiveDiff.RightDirty);

        app.Dialogs.YesNoCancelAnswer = () => null; // 저장할까요? → 취소
        vm.IsVerticalDual = true;
        await AppHarness.WaitUntilAsync(() => true, "단추 상태 알림 처리");

        Assert.False(vm.IsDualPane);
        Assert.False(vm.IsVerticalSplit);
        Assert.True(vm.IsSinglePane);
        Assert.False(vm.IsVerticalDual);
        Assert.NotNull(vm.ActiveDiff);

        // "가로"도 마찬가지
        vm.IsHorizontalDual = true;
        Assert.False(vm.IsDualPane);
        Assert.NotNull(vm.ActiveDiff);

        // 이번엔 저장하지 않고 닫기 → 세로 두 창으로 열린다
        app.Dialogs.YesNoCancelAnswer = () => false;
        vm.IsVerticalDual = true;
        Assert.True(vm.IsVerticalDual);
        Assert.Null(vm.ActiveDiff);
        Assert.Equal("1\nX\n3\n", File.ReadAllText(Path.Combine(dir, "b.txt")));
    });

    /// <summary>창을 최소 높이로 줄여도 세로 모드의 아래 창이 잘리지 않아야 한다.</summary>
    [Fact]
    public void Vertical_mode_fits_at_minimum_window_height() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.VerticalSplit = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var w = app.Window;
        w.WindowState = WindowState.Normal;
        w.Height = w.MinHeight;
        w.Width = w.MinWidth;
        var (top, bottom) = Bounds(app);
        var grid = w.PanesGrid;
        var gridBottom = grid.TranslatePoint(new Point(0, grid.ActualHeight), w).Y;
        Assert.True(bottom.Bottom <= gridBottom + 0.5, $"아래 창이 영역 밖으로 잘림: {bottom.Bottom} > {gridBottom}");
        Assert.True(top.Height >= 100 && bottom.Height >= 100, $"두 창 높이: {top.Height} / {bottom.Height}");
    });

    /// <summary>분할선으로 바꾼 비율은 미리보기·탐색 창을 켜고 꺼도 유지되고, 배치를 바꿀 때만 같은 크기로 돌아간다.</summary>
    [Fact]
    public void Dragged_ratio_survives_side_panels_and_resets_on_orientation_change() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.VerticalSplit = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var w = app.Window;
        var vm = app.Vm;
        w.TopRow.Height = new GridLength(3, GridUnitType.Star); // 분할선을 끈 결과

        vm.ShowPreview = !vm.ShowPreview;
        vm.ShowSidebar = !vm.ShowSidebar;
        vm.ShowPreview = !vm.ShowPreview;
        Assert.Equal(3, w.TopRow.Height.Value);
        var (top, bottom) = Bounds(app);
        Assert.True(top.Height > bottom.Height * 2, $"끌어 둔 비율 유지: {top.Height} / {bottom.Height}");

        app.Execute(CommandIds.ToggleSplitOrientation);
        app.Execute(CommandIds.ToggleSplitOrientation);
        Assert.Equal(1, w.TopRow.Height.Value);
        AssertStacked(app);
    });

    /// <summary>세로 모드에서는 단추 화살표·도움말이 위/아래로 바뀌고 Ctrl+↓/↑로도 복사한다. 가로 모드의 Ctrl+↓/↑는 목록에 그대로 둔다.</summary>
    [Fact]
    public void Vertical_mode_uses_up_down_names_and_arrow_keys() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var left = files.Dir("left");
        var right = files.Dir("right");
        files.File(@"left\top.txt", "from top");
        files.File(@"right\bottom.txt", "from bottom");
        using var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        var w = app.Window;
        var vm = app.Vm;

        Assert.Contains("오른쪽 창으로 복사", (string)w.CopyToRightButton.ToolTip);
        Assert.Equal("\uE72A", w.CopyToRightGlyph.Text);
        Assert.False(w.HandlePaneArrowKey(Key.Down, ModifierKeys.Control)); // 가로 모드: 목록이 쓴다

        app.Execute(CommandIds.ToggleSplitOrientation);
        Assert.Contains("아래 창으로 복사", (string)w.CopyToRightButton.ToolTip);
        Assert.Contains("Ctrl+↓", (string)w.CopyToRightButton.ToolTip);
        Assert.Contains("위 창으로 이동", (string)w.MoveToLeftButton.ToolTip);
        Assert.Equal("\uE74B", w.CopyToRightGlyph.Text);
        Assert.Equal("\uE74A", w.CopyToLeftGlyph.Text);
        Assert.Equal("아래", PaneNames.Side(right: true));
        Assert.Equal("위 창", PaneNames.Pane(right: false));

        // Ctrl+↓: 위(왼쪽) 창 선택 → 아래(오른쪽) 창으로 복사
        await AppHarness.WaitUntilAsync(() => vm.Left.ActiveTab.Items.Any(i => i.Name == "top.txt"), "위 목록");
        await app.SelectAsync(vm.Left, "top.txt");
        Assert.True(w.HandlePaneArrowKey(Key.Down, ModifierKeys.Control));
        await AppHarness.WaitUntilAsync(() => File.Exists(Path.Combine(right, "top.txt")), "아래 창으로 복사");

        // Ctrl+Shift+↑: 아래 창 선택 → 위 창으로 이동
        await AppHarness.WaitUntilAsync(() => vm.Right.ActiveTab.Items.Any(i => i.Name == "bottom.txt"), "아래 목록");
        await app.SelectAsync(vm.Right, "bottom.txt");
        Assert.True(w.HandlePaneArrowKey(Key.Up, ModifierKeys.Control | ModifierKeys.Shift));
        await AppHarness.WaitUntilAsync(() => File.Exists(Path.Combine(left, "bottom.txt")) && !File.Exists(Path.Combine(right, "bottom.txt")), "위 창으로 이동");

        // 수정 키 없는 ↓는 목록 이동이므로 건드리지 않는다
        Assert.False(w.HandlePaneArrowKey(Key.Down, ModifierKeys.None));
        Assert.Empty(app.Dialogs.Errors);
    });

    private static void AssertSideBySide(AppHarness app)
    {
        var (l, r) = Bounds(app);
        Assert.True(r.Left >= l.Right - 1, $"오른쪽 창이 왼쪽 창 오른편이어야 함: {l} / {r}");
        Assert.Equal(l.Top, r.Top, 1);
        Assert.Equal(l.Height, r.Height, 1);
        Assert.Equal(l.Width, r.Width, 2);
    }

    private static void AssertStacked(AppHarness app)
    {
        var (l, r) = Bounds(app);
        Assert.True(r.Top >= l.Bottom - 1, $"오른쪽 창이 왼쪽 창 아래여야 함: {l} / {r}");
        Assert.Equal(l.Left, r.Left, 1);
        Assert.Equal(l.Width, r.Width, 1);
        Assert.Equal(l.Height, r.Height, 2);
        Assert.Equal(Visibility.Visible, app.Window.PaneSplitter.Visibility);
        Assert.Equal(GridResizeDirection.Rows, app.Window.PaneSplitter.ResizeDirection);
    }

    private static (Rect Left, Rect Right) Bounds(AppHarness app)
    {
        var w = app.Window;
        w.UpdateLayout();
        Assert.Equal(Visibility.Visible, w.RightPane.Visibility);
        Rect Of(FrameworkElement e) => new(e.TranslatePoint(new Point(0, 0), w), new Size(e.ActualWidth, e.ActualHeight));
        var l = Of(w.LeftPane);
        var r = Of(w.RightPane);
        Assert.True(l.Width > 0 && l.Height > 0 && r.Width > 0 && r.Height > 0, $"두 창 크기: {l} / {r}");
        return (l, r);
    }
}
