using SideBySide.App.Commands;
using SideBySide.App.Services;
using SideBySide.Core.FileSystem;

namespace SideBySide.Scenarios.Tests;

/// <summary>
/// 비교 모드 복사의 강제 복사: 반대쪽이 더 최신이거나 수정 시각이 같아 건너뛸 파일이 있으면 목록을 보여 주고 강제로 덮어쓸지 묻는다.
/// 덮어쓴 파일은 백업해 두고 실행 취소로 되돌리며, 질문 사이에 대상이 바뀌었으면 다시 묻는다.
/// </summary>
public class CompareCopyScenarios
{
    private static readonly DateTime Old = new(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime New = new(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>왼쪽: older.txt(오래됨)·only.txt(왼쪽에만), 오른쪽: older.txt(더 최신, 내용 다름).</summary>
    private static (string Left, string Right) Prepare(TempFolder files)
    {
        var left = files.Dir("left");
        var right = files.Dir("right");
        File.SetLastWriteTimeUtc(files.File(@"left\older.txt", "left-old"), Old);
        File.SetLastWriteTimeUtc(files.File(@"right\older.txt", "right-newer-content"), New);
        File.SetLastWriteTimeUtc(files.File(@"left\only.txt", "only"), Old);
        return (left, right);
    }

    private static async Task<AppHarness> StartCompareAsync(string left, string right)
    {
        var app = await AppHarness.StartAsync(s =>
        {
            s.DualPane = true;
            s.CompareMode = true;
            s.ShowDifferencesOnly = false;
            s.Left.Tabs = [left];
            s.Right.Tabs = [right];
        });
        await AppHarness.WaitUntilAsync(() => app.Vm.Compare.IsActive && !app.Vm.Compare.IsRunning
                                               && app.Vm.Left.ActiveTab.Items.Any(i => i.Name == "older.txt"), "첫 비교");
        return app;
    }

    private static async Task SettledAsync(AppHarness app)
    {
        var transfers = (FileTransferService)app.Services.GetService(typeof(FileTransferService))!;
        await AppHarness.WaitUntilAsync(() => !app.Vm.Compare.IsRunning && !transfers.IsBusy, "복사·비교 마무리");
        await Task.Delay(300);
        await AppHarness.WaitUntilAsync(() => !app.Vm.Compare.IsRunning && !transfers.IsBusy, "다시 비교 마무리");
    }

    private static async Task CopyRightAsync(AppHarness app, params string[] names)
    {
        await app.SelectAsync(app.Vm.Left, names);
        app.Execute(CommandIds.CopyToRight);
        await AppHarness.WaitUntilAsync(() => app.Dialogs.ForceCopyAsked.Count > 0, "강제 복사 질문");
        await SettledAsync(app);
    }

    [Theory]
    [InlineData(ForceCopyChoice.Force)]
    [InlineData(ForceCopyChoice.Skip)]
    [InlineData(ForceCopyChoice.Cancel)]
    public void Only_not_newer_file_is_overwritten_only_when_forced(ForceCopyChoice answer) => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        using var app = await StartCompareAsync(left, right);
        app.Dialogs.ForceCopyAnswer = answer;

        await CopyRightAsync(app, "older.txt");

        var (asked, toRight) = Assert.Single(app.Dialogs.ForceCopyAsked);
        Assert.True(toRight);
        Assert.True(asked.IsEmpty);
        Assert.Equal(Path.Combine(right, "older.txt"), Assert.Single(asked.NotNewerFiles).Target);
        Assert.Equal(answer == ForceCopyChoice.Force ? "left-old" : "right-newer-content", File.ReadAllText(Path.Combine(right, "older.txt")));
        Assert.False(File.Exists(Path.Combine(right, "only.txt")));
        Assert.Empty(app.Dialogs.Errors);
    });

    [Theory]
    [InlineData(ForceCopyChoice.Force, true, true)]    // 강제 덮어쓰기
    [InlineData(ForceCopyChoice.Skip, false, true)]    // 건너뛰고 나머지만
    [InlineData(ForceCopyChoice.Cancel, false, false)] // 작업 취소
    public void Mixed_selection_follows_the_choice(ForceCopyChoice answer, bool overwritten, bool otherCopied) => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        using var app = await StartCompareAsync(left, right);
        app.Dialogs.ForceCopyAnswer = answer;

        await CopyRightAsync(app, "older.txt", "only.txt");

        Assert.False(Assert.Single(app.Dialogs.ForceCopyAsked).Plan.IsEmpty);
        Assert.Equal(overwritten ? "left-old" : "right-newer-content", File.ReadAllText(Path.Combine(right, "older.txt")));
        Assert.Equal(otherCopied, File.Exists(Path.Combine(right, "only.txt")));
        Assert.Empty(app.Dialogs.Errors);
        await AppHarness.AssertResponsiveAsync("강제 복사 후");
    });

    /// <summary>파일별 선택: 체크한 파일만 덮어쓰고 체크하지 않은 파일은 건너뛰며, 백업도 체크한 파일만 한다.</summary>
    [Fact]
    public void Only_checked_files_are_force_overwritten() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        File.SetLastWriteTimeUtc(files.File(@"left\second.txt", "left-second"), Old);
        File.SetLastWriteTimeUtc(files.File(@"right\second.txt", "right-second-newer"), New);
        using var app = await StartCompareAsync(left, right);
        app.Dialogs.ForceCopyAnswer = ForceCopyChoice.Force;
        app.Dialogs.ForceCopySelect = f => Path.GetFileName(f.Target) == "second.txt";

        await CopyRightAsync(app, "older.txt", "second.txt", "only.txt");

        Assert.Equal(2, Assert.Single(app.Dialogs.ForceCopyAsked).Plan.NotNewer);
        Assert.Equal("left-second", File.ReadAllText(Path.Combine(right, "second.txt")));
        Assert.Equal("right-newer-content", File.ReadAllText(Path.Combine(right, "older.txt")));
        Assert.True(File.Exists(Path.Combine(right, "only.txt")));
        Assert.Single(Directory.GetFiles(Path.Combine(app.DataDir, "OverwriteBackup"), "*", SearchOption.AllDirectories));
        Assert.Empty(app.Dialogs.Errors);
    });

    /// <summary>오른쪽 → 왼쪽 복사에서는 방향을 반대로 알린다.</summary>
    [Fact]
    public void Copy_to_left_reports_direction() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        using var app = await StartCompareAsync(right, left); // 왼쪽 창에 덮어쓸 쪽(더 최신)이 오도록 바꿔 연다
        app.Dialogs.ForceCopyAnswer = ForceCopyChoice.Cancel;

        await app.SelectAsync(app.Vm.Right, "older.txt");
        app.Execute(CommandIds.CopyToLeft);
        await AppHarness.WaitUntilAsync(() => app.Dialogs.ForceCopyAsked.Count > 0, "강제 복사 질문");
        await SettledAsync(app);

        Assert.False(Assert.Single(app.Dialogs.ForceCopyAsked).ToRight);
        Assert.Equal("right-newer-content", File.ReadAllText(Path.Combine(right, "older.txt")));
    });

    /// <summary>강제로 덮어쓴 파일은 실행 취소하면 백업해 둔 원래 내용(더 최신 파일)으로 돌아온다.</summary>
    [Fact]
    public void Undo_restores_force_overwritten_file() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        using var app = await StartCompareAsync(left, right);
        app.Dialogs.ForceCopyAnswer = ForceCopyChoice.Force;

        await CopyRightAsync(app, "older.txt");
        var target = Path.Combine(right, "older.txt");
        Assert.Equal("left-old", File.ReadAllText(target));
        var backupRoot = Path.Combine(app.DataDir, "OverwriteBackup");
        Assert.Single(Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories));

        app.Execute(CommandIds.Undo);
        // 기다리는 동안 대상 파일을 열지 않는다: 여는 순간이 앱의 되돌리기(이동)와 겹치면 서로 막는다
        await AppHarness.WaitUntilAsync(() => File.GetLastWriteTimeUtc(target) == New, "실행 취소로 원래 파일 복원");
        await SettledAsync(app);
        Assert.Equal("right-newer-content", File.ReadAllText(target));
        Assert.Equal(New, File.GetLastWriteTimeUtc(target));
        Assert.Empty(Directory.GetFiles(backupRoot, "*", SearchOption.AllDirectories));
        Assert.Empty(app.Dialogs.Errors);
    });

    /// <summary>질문이 떠 있는 동안 대상 파일이 바뀌면, 강제 복사를 골랐어도 묻지 않고 덮어쓰지 않고 충돌 대화상자로 다시 묻는다.</summary>
    [Fact]
    public void Target_changed_while_asking_is_asked_again() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        var (left, right) = Prepare(files);
        using var app = await StartCompareAsync(left, right);
        var target = Path.Combine(right, "older.txt");
        app.Dialogs.ForceCopyAnswer = ForceCopyChoice.Force;
        app.Dialogs.ConflictAnswer = ConflictChoice.Skip;
        app.Dialogs.WhileForceCopyAsked = () =>
        {
            File.WriteAllText(target, "edited meanwhile");
            File.SetLastWriteTimeUtc(target, New.AddDays(1));
        };

        await CopyRightAsync(app, "older.txt");

        Assert.Contains("충돌: older.txt", app.Dialogs.Asked);
        Assert.Equal("edited meanwhile", File.ReadAllText(target));
        Assert.Empty(app.Dialogs.Errors);
    });
}
