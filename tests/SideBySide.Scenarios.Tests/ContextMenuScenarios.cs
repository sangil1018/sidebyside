using Microsoft.Extensions.DependencyInjection;
using SideBySide.App.Commands;
using SideBySide.App.ViewModels;
using SideBySide.Core.Settings;
using SideBySide.Modules.SystemCleaner;
using SideBySide.Shell.Abstractions;

namespace SideBySide.Scenarios.Tests;

/// <summary>
/// Windows 우클릭 메뉴 대신 쓰는 가짜. 사용자가 메뉴에서 고른 것처럼 셸 동사를 앱에 먼저 보여 주고(가로채기),
/// 앱이 가로채지 않으면 Windows가 하듯 <see cref="ShellAction"/>을 실행한다.
/// </summary>
internal sealed class FakeContextMenu : IContextMenuService
{
    /// <summary>메뉴에서 고를 셸 동사 (null = 동사가 없는 항목, 예: 새로 만들기 → 텍스트 문서).</summary>
    public string? Verb { get; set; }

    /// <summary>앱이 가로채지 않았을 때 Windows가 하는 일 (현재 폴더를 받는다).</summary>
    public Action<string>? ShellAction { get; set; }

    public bool Intercepted { get; private set; }

    public void ShowForItems(IReadOnlyList<string> paths, int screenX, int screenY, bool extended, Func<string, bool>? interceptVerb = null,
        IReadOnlyList<ShellMenuItem>? appItems = null)
    {
    }

    public void ShowForFolder(string folderPath, int screenX, int screenY, bool extended, Func<string, bool>? interceptVerb = null,
        IReadOnlyList<ShellMenuItem>? appItems = null)
    {
        Intercepted = Verb is not null && interceptVerb?.Invoke(Verb) == true;
        if (!Intercepted) ShellAction?.Invoke(folderPath);
    }
}

/// <summary>빈 공간 우클릭 메뉴 (새로 만들기 등).</summary>
public class ContextMenuScenarios
{
    /// <summary>
    /// 빈 공간 우클릭 → 새로 만들기 → 폴더: 셸에 맡기면 폴더 창(사이트) 없이 실행돼 새 폴더가 목록에 나타나지 않고
    /// 이름 바꾸기도 시작되지 않았다. 앱의 새 폴더 명령으로 처리해 목록에 보이고 바로 이름을 바꿀 수 있어야 한다.
    /// </summary>
    [Fact]
    public void Background_menu_new_folder_shows_folder_and_starts_rename() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        files.File("a.txt");
        var menu = new FakeContextMenu
        {
            Verb = "NewFolder",
            ShellAction = folder => Directory.CreateDirectory(Path.Combine(folder, "New folder")),
        };
        using var app = await AppHarness.StartAsync(s => s.Left.Tabs = [files.Path],
            services: s => s.AddSingleton<IContextMenuService>(menu));
        var tab = app.Vm.Left.ActiveTab;
        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => i.Name == "a.txt"), "첫 목록");

        app.Vm.ShowContextMenu(app.Vm.Left, 0, 0, onBackground: true, extended: false);

        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => !i.IsPlaceholder && i.IsDirectory && i.IsEditing), "새 폴더 이름 바꾸기 시작");
        Assert.True(menu.Intercepted);
        Assert.Single(Directory.GetDirectories(files.Path));
        Assert.Empty(app.Dialogs.Errors);
    });
}

/// <summary>새 폴더를 만든 직후의 이름 바꾸기.</summary>
public class NewFolderScenarios
{
    /// <summary>
    /// 새 폴더를 만들고 목록을 읽는 사이(큰 폴더·느린 드라이브) 변경 감시가 다시 읽기를 걸면,
    /// 앞의 읽기가 취소되어 새 폴더의 이름 바꾸기가 시작되지 않았다.
    /// </summary>
    [Fact]
    public void Rename_starts_even_when_the_watcher_fires_while_loading() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        files.File("a.txt");
        using var app = await AppHarness.StartAsync(s => s.Left.Tabs = [files.Path]);
        var tab = app.Vm.Left.ActiveTab;
        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => i.Name == "a.txt"), "첫 목록");

        app.Execute(CommandIds.NewFolder);
        Assert.True(tab.IsLoading); // 아직 읽는 중에
        tab.OnRefreshTimer(null, EventArgs.Empty); // 감시 타이머가 울린다

        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => i.IsDirectory && i.IsEditing), "이름 바꾸기 시작", 3000);
        Assert.Empty(app.Dialogs.Errors);
    });

    /// <summary>읽는 중에 하위 폴더 검색으로 넘어가도 '읽는 중' 상태가 남지 않아, 검색을 끝낸 뒤 자동 갱신이 계속된다.</summary>
    [Fact]
    public void List_keeps_following_changes_after_a_subfolder_search() => UiThread.Run(async () =>
    {
        using var files = new TempFolder();
        files.File("a.txt");
        using var app = await AppHarness.StartAsync(s => s.Left.Tabs = [files.Path]);
        var tab = app.Vm.Left.ActiveTab;
        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => i.Name == "a.txt"), "첫 목록");
        tab.SearchSubfolders = true;
        tab.SearchText = "a";
        await tab.LoadAsync();
        await AppHarness.WaitUntilAsync(() => !tab.IsSearching, "검색 끝");

        tab.SearchText = string.Empty;
        tab.SearchSubfolders = false;
        files.File("b.txt");

        await AppHarness.WaitUntilAsync(() => tab.Items.Any(i => i.Name == "b.txt"), "자동 갱신", 5000);
        await AppHarness.WaitUntilAsync(() => !tab.IsLoading, "읽기 끝", 5000);
    });
}

/// <summary>빠른 실행의 휴지통 → 클리너 모듈.</summary>
public class RecycleBinScenarios
{
    /// <summary>휴지통을 누르면 Windows 휴지통 대신 클리너가 휴지통 화면으로 열린다 (꺼져 있었으면 켠다).</summary>
    [Fact]
    public void Recycle_bin_opens_cleaner_module() => UiThread.Run(async () =>
    {
        using var app = await AppHarness.StartAsync(s => s.Modules["cleaner"] = new ModuleSettings { Enabled = false, OpenMode = ModuleOpenMode.Panel });
        var vm = app.Vm;

        vm.OpenSystemPlace(SidebarViewModel.RecycleBinTarget);

        var settings = app.Services.GetRequiredService<AppSettings>();
        Assert.True(settings.Modules["cleaner"].Enabled);
        var tool = vm.Tools.PanelTools.Single(t => t.Id == "cleaner");
        var cleaner = (SystemCleanerViewModel)tool.View.DataContext;
        Assert.Equal(CleanerPage.RecycleBin, cleaner.Page);
        await AppHarness.WaitUntilAsync(() => !cleaner.IsBusy && cleaner.RecycleSummary.Length > 0, "휴지통 읽기");
        Assert.Empty(app.Dialogs.Errors);
    });
}
