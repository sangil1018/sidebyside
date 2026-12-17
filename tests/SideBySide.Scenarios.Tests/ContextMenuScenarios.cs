using Microsoft.Extensions.DependencyInjection;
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
