using System.Windows;
using SideBySide.Core.Localization;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>
/// 클리너 모듈: 휴지통 정리와 프로그램 제거. 빠른 실행의 '휴지통'을 누르면 휴지통 화면으로 열린다
/// (<see cref="ModuleInvocation.Action"/> = <see cref="RecycleBinAction"/>).
/// </summary>
public sealed class SystemCleanerModule(IModuleHost host) : ToolModuleBase(host)
{
    public const string RecycleBinAction = "recyclebin";
    public const string ProgramsAction = "programs";

    private SystemCleanerViewModel? _vm;

    public override void Open(ModuleInvocation invocation)
    {
        _ = View;
        if (_vm is null) return;
        var page = invocation.Action == ProgramsAction ? CleanerPage.Programs
            : invocation.Action == RecycleBinAction ? CleanerPage.RecycleBin
            : _vm.Page;
        _ = _vm.OpenAsync(page);
    }

    public override bool CanClose() => ConfirmCancelRunning(_vm?.IsBusy == true, L.T("클리너"));

    public override void OnClosed() => _vm?.Cancel();

    protected override FrameworkElement CreateView()
    {
        _vm = new SystemCleanerViewModel(Host);
        return new SystemCleanerView(_vm);
    }

    protected override void Dispose(bool disposing) => _vm?.Cancel();
}
