using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Shell;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using SideBySide.App.Commands;
using SideBySide.App.Infrastructure;
using SideBySide.App.Modules;
using SideBySide.App.Services;
using SideBySide.Core.Compare;
using SideBySide.Core.Diff;
using SideBySide.Core.Filtering;
using SideBySide.Core.FileSystem;
using SideBySide.Core.Rename;
using SideBySide.Core.Settings;
using SideBySide.Modules;
using SideBySide.Shell.Abstractions;
using SideBySide.Core.Localization;

namespace SideBySide.App.ViewModels;

/// <summary>
/// 메인 창 조정자: 모드/레이아웃 상태를 갖고 모든 명령(<see cref="CommandIds"/>)의 동작을 등록한다.
/// 실제 일은 탭/비교/파일 비교 뷰모델과 셸 서비스에 위임한다.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ExplorerContext _ctx;
    private readonly ThemeManager _theme;
    private readonly UndoService _undo;
    private readonly FileTransferService _transfers;
    private readonly IDriveService _drives;
    private readonly IFileManagerRegistration _fileManager;
    private readonly ModuleManager _modules;
    private readonly ISettingsStore _store;
    private readonly DispatcherTimer _noticeTimer;
    private CancellationTokenSource? _freeSpaceCts;
    private string? _freeSpaceRoot;
    private bool _swappingPanes;

    /// <summary>두 창(분할): 일반 탐색 창 두 개를 나란히. 비교는 <see cref="IsCompareMode"/>로 따로 켠다.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRightPaneVisible))]
    [NotifyPropertyChangedFor(nameof(IsSinglePane))]
    [NotifyPropertyChangedFor(nameof(IsHorizontalDual))]
    [NotifyPropertyChangedFor(nameof(IsVerticalDual))]
    private bool _isDualPane;

    /// <summary>두 창 배치: false면 가로 모드(좌우), true면 세로 모드(위아래). 왼쪽 창이 위, 오른쪽 창이 아래가 된다.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHorizontalDual))]
    [NotifyPropertyChangedFor(nameof(IsVerticalDual))]
    private bool _isVerticalSplit;

    /// <summary>탭 표시줄 위치 (위·왼쪽·오른쪽). 두 창에 함께 적용한다.</summary>
    [ObservableProperty]
    private TabPlacement _tabPlacement;

    /// <summary>두 창을 서로 비교. 켜면 두 창이 자동으로 켜지고, 두 창을 끄면 비교도 꺼진다.</summary>
    [ObservableProperty]
    private bool _isCompareMode;

    [ObservableProperty]
    private bool _showPreview;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSidebarVisible))]
    private bool _showSidebar;

    [ObservableProperty]
    private bool _showHidden;

    [ObservableProperty]
    private PaneViewModel _activePane;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDiffOpen))]
    private FileDiffViewModel? _activeDiff;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _selectionText = string.Empty;

    [ObservableProperty]
    private string _hiddenText = string.Empty;

    [ObservableProperty]
    private string _freeSpaceText = string.Empty;

    [ObservableProperty]
    private string _windowTitle = "SideBySide";

    /// <summary>상태 표시줄에 잠깐 보여줄 알림 (실행 취소 결과 등).</summary>
    [ObservableProperty]
    private string _notice = string.Empty;

    [ObservableProperty]
    private ViewMode _viewMode;

    /// <summary>Windows 작업 표시줄 진행률 (0..1).</summary>
    [ObservableProperty]
    private double _taskbarProgress;

    [ObservableProperty]
    private TaskbarItemProgressState _taskbarState;

    public MainViewModel(ExplorerContext ctx, ThemeManager theme, CommandHost commands, UndoService undo,
        FileTransferService transfers, IDriveService drives, IFileManagerRegistration fileManager, ModuleManager modules, ISettingsStore store)
    {
        _ctx = ctx;
        _store = store;
        _modules = modules;
        modules.Attach(this);
        _fileManager = fileManager;
        _theme = theme;
        _undo = undo;
        _transfers = transfers;
        _drives = drives;
        _transfers.Operations.CollectionChanged += OnOperationsChanged;
        Commands = commands;
        _noticeTimer = new DispatcherTimer(TimeSpan.FromSeconds(4), DispatcherPriority.Background, (_, _) =>
        {
            _noticeTimer!.Stop();
            Notice = string.Empty;
        }, Dispatcher.CurrentDispatcher);
        _noticeTimer.Stop();
        _undo.Changed += (_, _) => Commands.RaiseCanExecuteChanged();
        var s = ctx.Settings;
        LoadActiveSpaceIntoSettings(); // 활성 Space 상태 → 현재 화면 상태 (아래 창·비교 뷰모델이 읽는다)

        Left = new PaneViewModel(ctx, PaneSide.Left, s.Left);
        Right = new PaneViewModel(ctx, PaneSide.Right, s.Right);
        Sidebar = new SidebarViewModel(ctx, drives);
        Compare = new CompareViewModel(ctx);
        Preview = new PreviewViewModel();

        _isDualPane = s.DualPane;
        _isVerticalSplit = s.VerticalSplit;
        _tabPlacement = s.TabPlacement;
        Left.TabPlacement = Right.TabPlacement = _tabPlacement;
        PaneNames.IsVertical = _isVerticalSplit;
        _isCompareMode = s.DualPane && s.CompareMode;
        _showPreview = s.ShowPreview;
        _showSidebar = s.ShowSidebar;
        _showHidden = s.ShowHidden;
        _viewMode = s.ViewMode;
        _activePane = Left;
        Left.IsActive = true;
        _activeSpace = InitializeSpaces();

        foreach (var pane in new[] { Left, Right })
        {
            pane.StateChanged += (_, _) => OnPaneStateChanged(pane);
            pane.PropertyChanged += OnPanePropertyChanged;
        }

        Compare.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(CompareViewModel.Summary)) UpdateStatus();
        };
        Compare.FileDiffRequested += (_, files) => _ = OpenFileDiffAsync(files.Left, files.Right);
        ctx.FilterChanged += (_, _) => OnPropertyChanged(nameof(FilterSummary));

        RegisterCommands();
    }

    public CommandHost Commands { get; }

    public PaneViewModel Left { get; }

    public PaneViewModel Right { get; }

    public SidebarViewModel Sidebar { get; }

    public CompareViewModel Compare { get; }

    /// <summary>진행 중인 파일 작업 (하단 작업 줄).</summary>
    public System.Collections.ObjectModel.ObservableCollection<OperationViewModel> Operations => _transfers.Operations;

    public PreviewViewModel Preview { get; }

    /// <summary>켜고 끌 수 있는 도구 모듈 (오른쪽 도구 패널의 데이터 원본).</summary>
    public ModuleManager Tools => _modules;

    public bool IsRightPaneVisible => IsDualPane;

    /// <summary>
    /// 제목 표시줄의 "한 창" 단추. 세 단추(한 창·가로·세로) 모두 선택될 때(true)만 동작하고, 선택이 풀릴 때(false)는
    /// 다른 단추가 상태를 정하므로 무시한다 — 열린 파일 비교를 닫을지 묻고 취소하면 아무것도 바꾸지 않기 위해.
    /// </summary>
    public bool IsSinglePane
    {
        get => !IsDualPane;
        set
        {
            if (!value || !IsDualPane) return;
            if (CloseDiffForModeChange()) IsDualPane = false;
            else RefreshLayoutButtons();
        }
    }

    /// <summary>제목 표시줄의 "가로" 단추: 두 창을 좌우로.</summary>
    public bool IsHorizontalDual
    {
        get => IsDualPane && !IsVerticalSplit;
        set
        {
            if (value) SetDualLayout(vertical: false);
        }
    }

    /// <summary>제목 표시줄의 "세로" 단추: 두 창을 위아래로.</summary>
    public bool IsVerticalDual
    {
        get => IsDualPane && IsVerticalSplit;
        set
        {
            if (value) SetDualLayout(vertical: true);
        }
    }

    public bool IsSidebarVisible => ShowSidebar;

    public bool IsDiffOpen => ActiveDiff is not null;

    public TabViewModel ActiveTab => ActivePane.ActiveTab;

    public PaneViewModel OtherPane => ReferenceEquals(ActivePane, Left) ? Right : Left;

    /// <summary>상단 필터 칩에 표시할 요약. 필터가 없으면 빈 문자열.</summary>
    public string FilterSummary
    {
        get
        {
            var f = _ctx.Settings.Filter;
            if (f.IsEmpty) return string.Empty;
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(f.Exclude)) parts.Add(L.T("제외 ") + string.Join(", ", FilterSet.SplitPatterns(f.Exclude)));
            if (!string.IsNullOrWhiteSpace(f.Include)) parts.Add(L.T("포함 ") + string.Join(", ", FilterSet.SplitPatterns(f.Include)));
            return (f.Name.Length > 0 ? f.Name + ": " : string.Empty) + string.Join(" / ", parts);
        }
    }

    // ── 뷰와의 연결 (뷰가 구독) ──────────────────────────────────────

    public event EventHandler<PaneViewModel>? FocusPaneRequested;

    public event EventHandler<PaneViewModel>? FocusAddressRequested;

    public event EventHandler<PaneViewModel>? FocusSearchRequested;

    /// <summary>뷰가 선택 항목 위치를 계산해 <see cref="ShowContextMenu"/>를 호출하도록 요청.</summary>
    public event EventHandler<PaneViewModel>? ContextMenuRequested;

    // ── 시작 / 종료 ─────────────────────────────────────────────────

    public async Task InitializeAsync(IReadOnlyList<string> args)
    {
        RefreshFileManagerRegistration();
        _ = Sidebar.RefreshDrivesAsync();

        if (args.Count >= 2)
        {
            var (a, b) = (TabViewModel.NormalizePath(args[0]), TabViewModel.NormalizePath(args[1]));
            // 외부에서 연 비교는 지금 Space를 덮어쓰지 않고, 같은 쌍의 비교 Space(없으면 새로 만든 것)에서 연다
            if (File.Exists(a) && File.Exists(b))
            {
                // 파일 두 개: 각 파일의 폴더를 좌우에 열고 파일 비교 화면
                if (!PrepareSpaceForCompare(TabViewModel.ParentOf(a), TabViewModel.ParentOf(b))) StartCompare();
                await OpenFileDiffAsync(a, b);
                return;
            }

            if (Directory.Exists(a) && Directory.Exists(b))
            {
                if (!PrepareSpaceForCompare(a, b)) StartCompare();
                return;
            }
        }

        if (args.Count == 1)
        {
            // 두 창·비교 Space를 덮어쓰지 않도록 한 창 Space에서 연다
            PrepareSpaceForSingleOpen();
            await Left.ActiveTab.NavigateAsync(args[0]);
            return;
        }

        if (IsCompareMode) Compare.Enter(Left.ActiveTab, Right.ActiveTab);
        else if (IsDualPane) await Task.WhenAll(Left.LoadActiveAsync(), Right.LoadActiveAsync());
        else await Left.LoadActiveAsync();
    }

    /// <summary>두 창 비교를 (다시) 시작. 이미 두 창이면 현재 탭 경로로 재비교.</summary>
    private void StartCompare()
    {
        if (IsCompareMode)
        {
            Compare.Exit();
            Compare.Enter(Left.ActiveTab, Right.ActiveTab);
        }
        else
        {
            IsCompareMode = true; // 두 창이 꺼져 있으면 함께 켜진다
        }
    }

    public void SaveState()
    {
        var s = _ctx.Settings;
        s.Left = Left.SaveState();
        s.Right = Right.SaveState();
        s.DualPane = IsDualPane;
        s.CompareMode = IsCompareMode;
        s.VerticalSplit = IsVerticalSplit;
        s.TabPlacement = TabPlacement;
        s.ShowPreview = ShowPreview;
        s.ShowSidebar = ShowSidebar;
        s.ViewMode = ViewMode;
        Compare.SaveOptions();
        CaptureActiveSpace();
        MergeSpacesFromDisk();
    }

    /// <summary>창 닫기 전 확인 (파일 비교에 저장 안 된 변경이 있으면).</summary>
    public bool CanClose() => (ActiveDiff?.ConfirmClose() ?? true) && _modules.CanCloseAll();

    // ── 뷰에서 직접 호출 ────────────────────────────────────────────

    public void Activate(PaneViewModel pane)
    {
        if (!ReferenceEquals(ActivePane, pane)) ActivePane = pane;
    }

    public void OpenItem(PaneViewModel pane, FileItemViewModel item)
    {
        Activate(pane);
        if (item.IsPlaceholder) return;
        if (IsCompareMode && Compare.TryOpen(item)) return;

        if (item.IsDirectory)
        {
            _ = pane.ActiveTab.NavigateAsync(item.FullPath);
            return;
        }

        Run(() => _ctx.Launcher.Open(item.FullPath));
    }

    public void OpenInNewTab(PaneViewModel pane, FileItemViewModel item)
    {
        if (item.IsDirectory && !item.IsPlaceholder) pane.NewTab(item.FullPath, activate: false);
    }

    public async Task CommitRenameAsync(TabViewModel tab, FileItemViewModel item, string newName)
    {
        item.IsEditing = false;
        newName = newName.Trim();
        if (newName.Length == 0 || newName == item.Name) return;
        if (PathNames.Validate(newName) is { } error)
        {
            _ctx.Dialogs.ShowError(error);
            return;
        }

        var oldPath = item.FullPath;
        var oldName = item.Name;
        if (await _ctx.FileOperations.RenameAsync(oldPath, newName))
        {
            var newPath = Path.Combine(Path.GetDirectoryName(oldPath)!, newName);
            _undo.Push(L.T("이름 바꾸기"), () => _ctx.FileOperations.RenameAsync(newPath, oldName));
            await RefreshAfterChangeAsync(tab, [newName]);
        }
    }

    /// <summary>Ctrl+마우스 휠: 자세히 ↔ 중간 아이콘 ↔ 큰 아이콘.</summary>
    public void CycleViewMode(int direction)
    {
        if (IsCompareMode) return;
        var next = Math.Clamp((int)ViewMode + Math.Sign(direction), 0, (int)ViewMode.LargeIcons);
        ViewMode = (ViewMode)next;
    }

    public void ShowNotice(string text)
    {
        Notice = text;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    public void ShowContextMenu(PaneViewModel pane, int screenX, int screenY, bool onBackground, bool extended)
    {
        Activate(pane);
        var tab = pane.ActiveTab;
        var paths = tab.SelectedPaths;
        var folder = tab.IsThisPc || TabViewModel.IsVirtualFolder(tab.Path) ? null : tab.Path;
        var items = !onBackground && paths.Count > 0;
        // 켜진 모듈 중 대상에 맞는 도구를 메뉴 맨 위에 (꺼진 모듈은 검사도 하지 않는다)
        var appItems = _modules.HasEnabledModules
            ? _modules.BuildMenu(new MenuContext(items ? paths : [], folder, !items))
            : null;
        Run(() =>
        {
            if (items)
                _ctx.ContextMenu.ShowForItems(paths, screenX, screenY, extended, HandleShellVerb, appItems);
            else if (!tab.IsThisPc && Directory.Exists(tab.Path))
                _ctx.ContextMenu.ShowForFolder(tab.Path, screenX, screenY, extended, HandleShellVerb, appItems);
        });
    }

    public void NavigateActive(string path) => _ = ActiveTab.NavigateAsync(path);

    /// <summary>마우스 뒤로/앞으로 버튼: 마우스가 있는 창을 활성화하고 그 탭의 기록을 이동한다.</summary>
    public void GoHistory(PaneViewModel pane, bool back)
    {
        Activate(pane);
        _ = back ? pane.ActiveTab.GoBackAsync() : pane.ActiveTab.GoForwardAsync();
    }

    /// <summary>
    /// 휴지통·제어판 같은 시스템 위치를 연다. 휴지통은 Windows 휴지통 대신 클리너 모듈(휴지통 정리·프로그램 제거)을 연다.
    /// </summary>
    public void OpenSystemPlace(string target)
    {
        if (target.Equals(SidebarViewModel.RecycleBinTarget, StringComparison.OrdinalIgnoreCase))
        {
            _modules.EnableAndOpen(ModuleCatalog.CleanerId, new ModuleInvocation([], null, ModuleEntry.Toolbar, ModuleCatalog.CleanerRecycleBinAction));
            return;
        }

        try
        {
            _ctx.Launcher.OpenShellPlace(target);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowNotice(ex.Message);
        }
    }

    public async Task DropFilesAsync(TabViewModel target, IReadOnlyList<string> files, string? targetDirectory, bool move)
    {
        var source = DragSourcePane; // 끌기가 끝나면 비워지므로 await 전에 잡아 둔다
        var destination = targetDirectory ?? target.Path;
        if (destination.Length == 0 || files.Count == 0) return;
        if (files.Any(f => PathNames.IsSameOrChildOf(destination, f))) return; // 자기 자신/하위로 이동 금지
        if (files.All(f => string.Equals(Path.GetDirectoryName(f), destination, StringComparison.OrdinalIgnoreCase))) return;

        var ok = await TransferAsync(files, destination, move);
        if (!ok) return;

        await RefreshAfterChangeAsync(target, files.Select(Path.GetFileName).OfType<string>().ToList());
        // 두 창 사이 이동이면 원본 창도 갱신 (비교 중이면 위에서 양쪽이 다시 비교된다)
        if (move && IsRightPaneVisible && !IsCompareMode && source is not null && !ReferenceEquals(source.ActiveTab, target))
            await RefreshAfterChangeAsync(source.ActiveTab, []);
    }

    /// <summary>지금 끌고 있는 파일이 시작된 창. 두 창 사이 끌기는 기본이 복사라서 드롭 쪽에서 구분하는 데 쓴다.</summary>
    public PaneViewModel? DragSourcePane { get; set; }

    // ── 명령 등록 ───────────────────────────────────────────────────

    private void RegisterCommands()
    {
        var c = Commands;

        // 모드·레이아웃
        c.Register(CommandIds.ToggleDualPane, ToggleDualPane);
        c.Register(CommandIds.ToggleSplitOrientation, () => SetDualLayout(!IsVerticalSplit));
        c.Register(CommandIds.ToggleCompare, ToggleCompare);
        c.Register(CommandIds.TogglePreview, () => ShowPreview = !ShowPreview);
        c.Register(CommandIds.ToggleSidebar, () => ShowSidebar = !ShowSidebar);
        c.Register(CommandIds.ToggleHidden, () => ShowHidden = !ShowHidden);
        c.Register(CommandIds.ToggleTheme, () => _ctx.Settings.Theme = _theme.Cycle());
        c.Register(CommandIds.OpenSettings, OpenSettings);
        foreach (var module in ModuleCatalog.All)
            c.Register(module.CommandId, () => _modules.OpenFromToolbar(module.Id), () => _modules.IsEnabled(module));
        c.Register(CommandIds.ViewDetails, () => ViewMode = ViewMode.Details);
        c.Register(CommandIds.ViewMediumIcons, () => { if (!IsCompareMode) ViewMode = ViewMode.MediumIcons; });
        c.Register(CommandIds.ViewLargeIcons, () => { if (!IsCompareMode) ViewMode = ViewMode.LargeIcons; });
        // canExecute가 false면 키 입력이 처리되지 않고 컨트롤 기본 동작(Tab 이동 등)으로 넘어간다
        c.Register(CommandIds.SwitchPane, () =>
        {
            ActivePane = OtherPane;
            FocusPaneRequested?.Invoke(this, ActivePane);
        }, () => IsRightPaneVisible);
        c.Register(CommandIds.SwapPanes, SwapPanes, () => IsRightPaneVisible);

        // 탭
        c.Register(CommandIds.NewTab, () => ActivePane.NewTab());
        c.Register(CommandIds.CloseTab, () => ActivePane.CloseTab(null));
        c.Register(CommandIds.NextTab, () => ActivePane.CycleTab(1));
        c.Register(CommandIds.PrevTab, () => ActivePane.CycleTab(-1));

        // 탐색
        c.Register(CommandIds.Back, () => _ = ActiveTab.GoBackAsync());
        c.Register(CommandIds.Forward, () => _ = ActiveTab.GoForwardAsync());
        c.Register(CommandIds.Up, () => _ = ActiveTab.GoUpAsync());
        c.Register(CommandIds.Refresh, Refresh);
        c.Register(CommandIds.FocusAddress, () => FocusAddressRequested?.Invoke(this, ActivePane));
        c.Register(CommandIds.FocusSearch, () => FocusSearchRequested?.Invoke(this, ActivePane));
        c.Register(CommandIds.SearchSubfolders, () => ActiveTab.SearchSubfolders = !ActiveTab.SearchSubfolders);
        c.Register(CommandIds.Cancel, Cancel, () => (IsCompareMode && Compare.IsRunning) || ActiveTab.SearchText.Length > 0 || _ctx.CutPaths.Count > 0);

        // 파일 작업
        c.Register(CommandIds.Open, OpenSelection);
        c.Register(CommandIds.Undo, () => _ = UndoAsync());
        c.Register(CommandIds.Rename, Rename);
        c.Register(CommandIds.Delete, () => _ = DeleteAsync(permanent: false));
        c.Register(CommandIds.DeletePermanent, () => _ = DeleteAsync(permanent: true));
        c.Register(CommandIds.Copy, () => SetClipboard(cut: false));
        c.Register(CommandIds.Cut, () => SetClipboard(cut: true));
        c.Register(CommandIds.Paste, () => _ = PasteAsync());
        c.Register(CommandIds.NewFolder, () => CreateNew(folder: true));
        c.Register(CommandIds.NewTextFile, () => CreateNew(folder: false));
        c.Register(CommandIds.Properties, () =>
        {
            var target = ActiveTab.SelectedPaths.FirstOrDefault() ?? ActiveTab.Path;
            if (target.Length > 0) Run(() => _ctx.Launcher.ShowProperties(target));
        });
        c.Register(CommandIds.CopyPath, () =>
        {
            var paths = ActiveTab.SelectedPaths;
            var text = paths.Count > 0 ? string.Join("\r\n", paths.Select(p => $"\"{p}\"")) : ActiveTab.Path;
            if (text.Length > 0) _ctx.Clipboard.SetText(text);
        });
        c.Register(CommandIds.ShowContextMenu, () => ContextMenuRequested?.Invoke(this, ActivePane));
        c.Register(CommandIds.OpenTerminal, () =>
        {
            if (!ActiveTab.IsThisPc) Run(() => _ctx.Launcher.OpenTerminal(ActiveTab.Path));
        });
        c.Register(CommandIds.PinFavorite, () =>
        {
            var target = ActiveTab.SelectedItem is { IsDirectory: true, IsPlaceholder: false } dir ? dir.FullPath : ActiveTab.Path;
            Sidebar.Pin(target);
        });
        c.Register(CommandIds.EjectDrive, () =>
        {
            var root = ActiveTab.SelectedItem is { IsDrive: true } drive ? drive.FullPath : Path.GetPathRoot(ActiveTab.Path);
            if (!string.IsNullOrEmpty(root)) _ = EjectAsync(root);
        });
        c.Register(CommandIds.CopyToRight, () => _ = CopyBetweenPanesAsync(Left, Right, move: false), () => IsRightPaneVisible);
        c.Register(CommandIds.CopyToLeft, () => _ = CopyBetweenPanesAsync(Right, Left, move: false), () => IsRightPaneVisible);
        c.Register(CommandIds.MoveToRight, () => _ = CopyBetweenPanesAsync(Left, Right, move: true), () => IsRightPaneVisible);
        c.Register(CommandIds.MoveToLeft, () => _ = CopyBetweenPanesAsync(Right, Left, move: true), () => IsRightPaneVisible);

        // 필터
        c.Register(CommandIds.EditFilter, EditFilter);
        c.Register(CommandIds.ClearFilter, () => _ctx.SetFilter(FilterSettings.None));

        // 비교
        c.Register(CommandIds.NextDifference, () => GoToDifference(forward: true), () => IsCompareMode);
        c.Register(CommandIds.PrevDifference, () => GoToDifference(forward: false), () => IsCompareMode);
        c.Register(CommandIds.ToggleDifferencesOnly, () => Compare.ShowDifferencesOnly = !Compare.ShowDifferencesOnly);
        c.Register(CommandIds.CompareSelectedFiles, CompareSelectedFiles);

        // Space
        c.Register(CommandIds.NewSpace, NewSpace);
        c.Register(CommandIds.NextSpace, () => StepSpace(1), () => Spaces.Count > 1);
        c.Register(CommandIds.PrevSpace, () => StepSpace(-1), () => Spaces.Count > 1);
        for (var n = 1; n <= CommandIds.SpaceSlots; n++)
        {
            var index = n - 1;
            c.Register(CommandIds.SwitchSpace(n), () => SwitchSpaceAt(index), () => index < Spaces.Count);
        }

        c.Register(CommandIds.RenameSpace, () => RenameSpace(ActiveSpace));
        c.Register(CommandIds.DuplicateSpace, () => DuplicateSpace(ActiveSpace));
        c.Register(CommandIds.DeleteSpace, () => DeleteSpace(ActiveSpace), () => Spaces.Count > 1);

        // 파일 비교 화면
        c.Register(CommandIds.DiffNext, () => ActiveDiff?.Next());
        c.Register(CommandIds.DiffPrev, () => ActiveDiff?.Previous());
        c.Register(CommandIds.DiffApplyToRight, () => ActiveDiff?.Apply(DiffSide.Right));
        c.Register(CommandIds.DiffApplyToLeft, () => ActiveDiff?.Apply(DiffSide.Left));
        c.Register(CommandIds.DiffSave, () => ActiveDiff?.Save());
        c.Register(CommandIds.DiffUndo, () => ActiveDiff?.Undo());
        c.Register(CommandIds.DiffToggleEdit, () => ActiveDiff?.ToggleEdit());
        c.Register(CommandIds.DiffClose, CloseDiff);
    }

    // ── 명령 구현 ───────────────────────────────────────────────────

    /// <summary>한 창 ↔ 두 창(분할). 비교는 따로 켠다.</summary>
    private void ToggleDualPane()
    {
        if (!CloseDiffForModeChange()) return;
        IsDualPane = !IsDualPane;
    }

    /// <summary>두 창을 가로(좌우) 또는 세로(위아래) 배치로 켠다. 한 창이었으면 두 창으로 바꾼다.</summary>
    private void SetDualLayout(bool vertical)
    {
        if (!IsDualPane && !CloseDiffForModeChange())
        {
            // 파일 비교 닫기를 취소: 배치도 그대로 두고, 누른 단추가 선택된 채 남지 않게 한다
            RefreshLayoutButtons();
            return;
        }

        IsVerticalSplit = vertical;
        IsDualPane = true;
    }

    /// <summary>
    /// 단추를 눌렀지만 상태를 바꾸지 않았을 때, 라디오 단추 선택을 실제 상태로 되돌린다.
    /// 바인딩이 값을 쓰는 도중에는 다시 읽지 않을 수 있어 그 처리가 끝난 뒤에 알린다.
    /// </summary>
    private void RefreshLayoutButtons()
        => Dispatcher.CurrentDispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(IsSinglePane));
            OnPropertyChanged(nameof(IsHorizontalDual));
            OnPropertyChanged(nameof(IsVerticalDual));
        }, DispatcherPriority.Input);

    partial void OnIsVerticalSplitChanged(bool value) => PaneNames.IsVertical = value;

    partial void OnTabPlacementChanged(TabPlacement value)
    {
        Left.TabPlacement = Right.TabPlacement = value;
        _ctx.Settings.TabPlacement = value;
    }

    /// <summary>두 창 비교 켜기/끄기. 두 창이 꺼져 있으면 함께 켠다.</summary>
    private void ToggleCompare()
    {
        if (!CloseDiffForModeChange()) return;
        IsCompareMode = !IsCompareMode;
    }

    /// <summary>좌우 창의 탭을 통째로 맞바꾼다. 활성 창은 화면 위치 그대로 두고, 비교 중이면 바꾼 뒤 다시 비교한다.</summary>
    private void SwapPanes()
    {
        if (!IsRightPaneVisible || !CloseDiffForModeChange()) return;

        var comparing = IsCompareMode;
        _swappingPanes = true;
        try
        {
            if (comparing) Compare.Exit();
            Left.SwapTabsWith(Right);
        }
        finally
        {
            _swappingPanes = false;
        }

        if (comparing) Compare.Enter(Left.ActiveTab, Right.ActiveTab);
        OnPropertyChanged(nameof(ActiveTab));
        OnPaneStateChanged(ActivePane);
        FocusPaneRequested?.Invoke(this, ActivePane);
    }

    private bool CloseDiffForModeChange()
    {
        if (ActiveDiff is null) return true;
        if (!ActiveDiff.ConfirmClose()) return false;
        ActiveDiff = null;
        return true;
    }

    partial void OnIsDualPaneChanged(bool value)
    {
        if (!value)
        {
            IsCompareMode = false;
            if (ReferenceEquals(ActivePane, Right)) ActivePane = Left;
        }
        else if (!IsCompareMode && !_applyingSpace)
        {
            // 처음 열린 오른쪽 창은 아직 목록이 없으므로 불러온다
            _ = Right.LoadActiveAsync();
        }

        Commands.RaiseCanExecuteChanged(); // 반대쪽 창 복사/이동, 차이 이동 등의 사용 가능 여부
        UpdateStatus();
        SyncRepositoryPanels();
        FocusPaneRequested?.Invoke(this, ActivePane);
    }

    partial void OnIsCompareModeChanged(bool value)
    {
        if (_applyingSpace)
        {
            // Space 적용 중: 비교 종료·시작은 Space 전환이 직접 한다
        }
        else if (value)
        {
            if (!IsDualPane) IsDualPane = true;
            Compare.Enter(Left.ActiveTab, Right.ActiveTab);
        }
        else
        {
            Compare.Exit();
        }

        Commands.RaiseCanExecuteChanged();
        UpdateStatus();
    }

    partial void OnShowHiddenChanged(bool value) => _ctx.SetShowHidden(value);

    partial void OnShowPreviewChanged(bool value)
    {
        if (value) _ = Preview.ShowAsync(ActiveTab.SelectedItem);
        else Preview.Clear();
    }

    partial void OnActivePaneChanged(PaneViewModel value)
    {
        Left.IsActive = ReferenceEquals(value, Left);
        Right.IsActive = ReferenceEquals(value, Right);
        OnPaneStateChanged(value);
    }

    partial void OnActiveDiffChanged(FileDiffViewModel? value)
    {
        if (value is null) FocusPaneRequested?.Invoke(this, ActivePane);
    }

    private void Refresh()
    {
        if (IsCompareMode) _ = Compare.RunAsync(clearCache: true, keepSelection: true);
        else _ = ActiveTab.RefreshAsync();
        _ = Sidebar.RefreshDrivesAsync();
    }

    private void Cancel()
    {
        if (IsCompareMode && Compare.IsRunning) Compare.Cancel();
        else if (ActiveTab.SearchText.Length > 0) ActiveTab.SearchText = string.Empty;
        else if (_ctx.CutPaths.Count > 0) _ctx.SetCut([]);
    }

    private void OpenSelection()
    {
        var items = ActiveTab.SelectedItems.Where(i => !i.IsPlaceholder).ToList();
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            OpenItem(ActivePane, items[0]);
            return;
        }

        foreach (var file in items.Where(i => !i.IsDirectory).Take(20))
            Run(() => _ctx.Launcher.Open(file.FullPath));
    }

    private void Rename()
    {
        var tab = ActiveTab;
        var items = tab.SelectedItems.Where(i => !i.IsPlaceholder && !i.IsDrive).ToList();
        if (items.Count == 1)
        {
            BeginRename(tab, items[0]);
        }
        else if (items.Count > 1 && _ctx.Dialogs.BatchRename(items.Select(i => i.FullPath).ToList()) is { Count: > 0 } applied)
        {
            var reverse = applied.Select(p => new RenamePreview(p.NewPath, p.OriginalName, null)).ToList();
            _undo.Push(L.F("이름 바꾸기 ({0}개)", applied.Count), () => Task.Run(() =>
            {
                try
                {
                    BatchRenamer.Apply(reverse);
                    return true;
                }
                catch (BatchRenameException)
                {
                    return false;
                }
            }));
            _ = RefreshAfterChangeAsync(tab, []);
        }
    }

    private static void BeginRename(TabViewModel tab, FileItemViewModel item)
    {
        item.EditName = item.Name;
        tab.RequestSelect([item.Name], beginRename: true);
    }

    private async Task DeleteAsync(bool permanent)
    {
        var tab = ActiveTab;
        var paths = tab.SelectedPaths;
        if (paths.Count == 0) return;
        if (permanent && !_ctx.Dialogs.Confirm(
                paths.Count == 1 ? L.F("'{0}'을(를) 영구적으로 삭제할까요?\n휴지통을 거치지 않으며 되돌릴 수 없습니다.", Path.GetFileName(paths[0]))
                                 : L.F("{0}개 항목을 영구적으로 삭제할까요?\n휴지통을 거치지 않으며 되돌릴 수 없습니다.", paths.Count),
                L.T("영구 삭제")))
            return;

        var title = (permanent ? L.T("영구 삭제") : L.T("휴지통으로 이동")) + L.F(" · {0:N0}개", paths.Count);
        if (!await _transfers.RunIndeterminateAsync(title, tab.Path, () => _ctx.FileOperations.DeleteAsync(paths, permanent))) return;
        if (!permanent)
        {
            _undo.Push(L.F("삭제 ({0}개)", paths.Count), async () =>
            {
                var restored = await _ctx.FileOperations.RestoreFromRecycleBinAsync(paths);
                return restored.Count == paths.Count;
            });
        }

        await RefreshAfterChangeAsync(tab, []);
    }

    private void SetClipboard(bool cut)
    {
        var paths = ActiveTab.SelectedPaths;
        if (paths.Count == 0) return;
        _ctx.Clipboard.SetFiles(paths, cut);
        _ctx.SetCut(cut ? paths : []);
    }

    private async Task PasteAsync()
    {
        var tab = ActiveTab;
        if (tab.IsThisPc || _ctx.Clipboard.GetFiles() is not { } clip || clip.Paths.Count == 0) return;

        var sameFolder = clip.Paths.All(p => string.Equals(Path.GetDirectoryName(p), tab.Path, StringComparison.OrdinalIgnoreCase));
        if (clip.Cut && sameFolder) return;
        var ok = await TransferAsync(clip.Paths, tab.Path, move: clip.Cut);
        if (ok && clip.Cut)
        {
            _ctx.Clipboard.Clear();
            _ctx.SetCut([]);
        }

        if (ok) await RefreshAfterChangeAsync(tab, clip.Paths.Select(Path.GetFileName).OfType<string>().ToList());
    }

    private async void CreateNew(bool folder)
    {
        var tab = ActiveTab;
        if (tab.IsThisPc) return;
        try
        {
            var path = folder ? _ctx.FileOperations.CreateFolder(tab.Path) : _ctx.FileOperations.CreateTextFile(tab.Path);
            var name = Path.GetFileName(path);
            _undo.Push(folder ? L.T("새 폴더 만들기") : L.T("새 파일 만들기"), () => _ctx.FileOperations.DeleteAsync([path], permanent: false));
            if (tab.IsCompareView) await Compare.RunAsync(clearCache: true, select: [name]);
            else await tab.LoadAsync([name]);

            var item = tab.Items.FirstOrDefault(i => i.Name == name && !i.IsPlaceholder);
            if (item is not null) BeginRename(tab, item);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ctx.Dialogs.ShowError(ex.Message);
        }
    }

    private async Task CopyBetweenPanesAsync(PaneViewModel from, PaneViewModel to, bool move)
    {
        if (!IsRightPaneVisible) return;
        var paths = from.ActiveTab.SelectedPaths;
        var destination = to.ActiveTab.Path;
        if (paths.Count == 0)
        {
            var side = PaneNames.Pane(right: !ReferenceEquals(from, Left));
            ShowNotice(move ? L.F("{0}에서 이동할 항목을 선택하세요.", side) : L.F("{0}에서 복사할 항목을 선택하세요.", side));
            return;
        }

        if (destination.Length == 0)
        {
            var side = PaneNames.Pane(right: !ReferenceEquals(to, Left));
            ShowNotice(move ? L.F("{0}에서 이동할 대상 폴더를 여세요.", side) : L.F("{0}에서 복사할 대상 폴더를 여세요.", side));
            return;
        }

        if (paths.Any(p => PathNames.IsSameOrChildOf(destination, p))) return; // 자기 자신/하위로 금지
        if (IsCompareMode && !Directory.Exists(destination)) Directory.CreateDirectory(destination);
        if (IsCompareMode && !move)
        {
            if (!await CopyCompareAsync(paths, destination, toRight: ReferenceEquals(to, Right))) return;
        }
        else if (!await TransferAsync(paths, destination, move)) return;

        await RefreshAfterChangeAsync(to.ActiveTab, []);
        if (move && !IsCompareMode) await RefreshAfterChangeAsync(from.ActiveTab, []);
    }

    private void EditFilter()
    {
        var result = _ctx.Dialogs.EditFilter(_ctx.Settings.Filter, _ctx.Settings.FilterPresets);
        if (result is not null) _ctx.SetFilter(result);
    }

    private void GoToDifference(bool forward)
    {
        if (!IsCompareMode) return;
        var tab = ActiveTab;
        var from = tab.SelectedItem is { } item ? tab.Items.IndexOf(item) : -1;
        var index = Compare.FindDifference(tab, from, forward);
        if (index >= 0) tab.RequestSelectIndices([index]);
    }

    private void CompareSelectedFiles()
    {
        var active = ActiveTab.SelectedItems.Where(i => !i.IsPlaceholder && !i.IsDirectory).ToList();
        if (IsCompareMode && ActiveTab.SelectedItem is { Row: { Left: not null, Right: not null } row } && !row.IsDirectory)
        {
            _ = OpenFileDiffAsync(row.Left.FullPath, row.Right.FullPath);
            return;
        }

        if (active.Count == 2)
        {
            _ = OpenFileDiffAsync(active[0].FullPath, active[1].FullPath);
            return;
        }

        var left = Left.ActiveTab.SelectedItem;
        var right = Right.ActiveTab.SelectedItem;
        if (IsRightPaneVisible && left is { IsDirectory: false, IsPlaceholder: false } && right is { IsDirectory: false, IsPlaceholder: false })
            _ = OpenFileDiffAsync(left.FullPath, right.FullPath);
        else
            _ctx.Dialogs.ShowError(L.T("비교할 파일을 두 창에서 하나씩 선택하거나, 한 창에서 두 개를 선택하세요."));
    }

    /// <summary>
    /// 기본 파일 관리자가 켜져 있으면 등록을 갱신한다: 실행 파일 위치가 바뀌었거나,
    /// 이전 버전에서 켠 경우 새로 추가된 항목("새 창에서 열기")을 채운다. 원래 값 백업은 처음 한 번만 하므로 반복해도 안전.
    /// </summary>
    private void RefreshFileManagerRegistration()
    {
        // 자동화(테스트) 인스턴스는 사용자의 기본 파일 관리자 등록을 자기 exe 경로로 바꾸지 않는다
        if (AutomationMode.IsOn) return;
        try
        {
            if (_fileManager.IsEnabled && Environment.ProcessPath is { } exe) _fileManager.Enable(exe);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // 갱신 실패는 시작을 막지 않는다
        }
    }

    /// <summary>창 열기 단축키가 바뀌었다 (창이 다시 등록한다).</summary>
    public event EventHandler? OpenShortcutChanged;

    private void OpenSettings()
    {
        var settings = _ctx.Settings;
        var current = new AppPreferences(
            settings.Theme,
            settings.Language,
            _fileManager.IsEnabled,
            settings.OpenShortcut,
            HotkeyAgent.IsEnabled,
            settings.SystemPlaces.ToList(),
            new Dictionary<string, string>(settings.KeyBindings),
            settings.AccentColor,
            ModuleCatalog.All.ToDictionary(m => m.Id, m => new ModulePreference(
                _modules.IsEnabled(m),
                settings.Modules.TryGetValue(m.Id, out var ms) ? ms.OpenMode : Core.Settings.ModuleOpenMode.Default)));
        var result = _ctx.Dialogs.EditPreferences(current);
        if (result is null)
        {
            // 설정 창에서 미리 보여 준 포인트 색을 되돌린다
            _theme.Accent = settings.AccentColor;
            _theme.Apply(settings.Theme);
            return;
        }

        if (!string.Equals(result.AccentColor, current.AccentColor, StringComparison.Ordinal) || !string.Equals(_theme.Accent, result.AccentColor, StringComparison.Ordinal))
        {
            settings.AccentColor = result.AccentColor;
            _theme.Accent = result.AccentColor;
            _theme.Apply(settings.Theme);
        }

        var moduleChanges = result.Modules
            .Where(kv => !current.Modules.TryGetValue(kv.Key, out var before) || before != kv.Value)
            .ToDictionary(kv => kv.Key, kv => (kv.Value.Enabled, kv.Value.OpenMode));
        if (moduleChanges.Count > 0)
        {
            _modules.Apply(moduleChanges);
            Commands.RaiseCanExecuteChanged();
        }

        if (result.Language != current.Language)
        {
            settings.Language = result.Language;
            ShowNotice(result.Language == AppLanguage.English
                ? "The language will change the next time SideBySide starts."
                : L.T("언어는 다시 시작하면 바뀝니다."));
        }

        if (!result.SystemPlaces.SequenceEqual(current.SystemPlaces))
        {
            settings.SystemPlaces = result.SystemPlaces.ToList();
            Sidebar.Refresh();
        }

        if (result.KeyBindings.Count != current.KeyBindings.Count
            || result.KeyBindings.Any(kv => !current.KeyBindings.TryGetValue(kv.Key, out var v) || v != kv.Value))
        {
            settings.KeyBindings = new Dictionary<string, string>(result.KeyBindings);
            CommandRegistry.ApplyOverrides(settings.KeyBindings);
            Commands.RebindAll();
        }

        if (result.Theme != current.Theme)
        {
            _ctx.Settings.Theme = result.Theme;
            _theme.Apply(result.Theme);
        }

        var shortcutChanged = result.OpenShortcut != current.OpenShortcut;
        var whenClosedChanged = result.ShortcutWhenClosed != current.ShortcutWhenClosed;
        if (shortcutChanged || whenClosedChanged)
        {
            _ctx.Settings.OpenShortcut = result.OpenShortcut;
            try
            {
                // 에이전트를 먼저 정리한 뒤 창이 다시 등록한다 (켜면 창은 등록을 풀고 에이전트를 띄운다)
                if (result.ShortcutWhenClosed) HotkeyAgent.Enable(result.OpenShortcut);
                else if (whenClosedChanged) HotkeyAgent.Disable();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _ctx.Dialogs.ShowError(L.T("단축키 백그라운드 실행 설정을 바꾸지 못했습니다.\n") + ex.Message);
            }

            OpenShortcutChanged?.Invoke(this, EventArgs.Empty);
        }

        if (result.DefaultFileManager == current.DefaultFileManager) return;
        try
        {
            if (result.DefaultFileManager)
                _fileManager.Enable(Environment.ProcessPath ?? throw new InvalidOperationException(L.T("실행 파일 경로를 찾을 수 없습니다.")));
            else
                _fileManager.Disable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ctx.Dialogs.ShowError(L.T("기본 파일 관리자 설정을 바꾸지 못했습니다.\n") + ex.Message);
        }
    }

    private async Task OpenFileDiffAsync(string left, string right)
    {
        if (ActiveDiff is not null)
        {
            if (!ActiveDiff.ConfirmClose()) return;
            ActiveDiff = null;
        }

        ActiveDiff = await FileDiffViewModel.LoadAsync(left, right, _ctx.Settings.Diff, _ctx.Dialogs, o => _ctx.Settings.Diff = o);
    }

    private void CloseDiff()
    {
        if (ActiveDiff is null || !ActiveDiff.ConfirmClose()) return;
        ActiveDiff = null;
        if (IsCompareMode) _ = Compare.RunAsync(clearCache: true, keepSelection: true);
    }

    // ── 상태 ────────────────────────────────────────────────────────

    private void OnPanePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(PaneViewModel.ActiveTab) || sender is not PaneViewModel pane) return;
        if (_swappingPanes) return; // 창 바꾸기 중: 양쪽이 다 바뀐 뒤 SwapPanes가 한 번에 처리한다
        if (IsCompareMode && !_applyingSpace) // Space 적용 중: 탭 교체 뒤 ApplySpace가 비교를 한 번에 다시 시작한다
        {
            // 비교 중 탭을 바꾸면 새 탭 기준으로 다시 비교
            Compare.Exit();
            Compare.Enter(Left.ActiveTab, Right.ActiveTab);
        }

        if (ReferenceEquals(pane, ActivePane)) OnPropertyChanged(nameof(ActiveTab));
    }

    private void OnPaneStateChanged(PaneViewModel pane)
    {
        Diag.Hit("Main.PaneStateChanged");
        if (!ReferenceEquals(pane, ActivePane)) return;
        UpdateStatus();
        if (ShowPreview) _ = Preview.ShowAsync(ActiveTab.SelectedItem);
        SyncRepositoryPanels();
    }

    /// <summary>한 창 모드에서 git 저장소·SVN 작업 사본 폴더에 들어가면 해당 패널을 연다 (같은 폴더·같은 구성이면 모듈 관리자가 무시한다).</summary>
    private void SyncRepositoryPanels()
    {
        var tab = ActiveTab;
        var folder = tab.IsThisPc || TabViewModel.IsVirtualFolder(tab.Path) ? null : tab.Path;
        _modules.SyncRepositoryPanels(folder, singlePane: !IsDualPane);
    }

    private void UpdateStatus()
    {
        var tab = ActiveTab;
        WindowTitle = $"{tab.Title} - SideBySide";
        StatusText = IsCompareMode ? Compare.Summary
            : tab.IsSearching ? L.F("검색 중… {0:N0}개 찾음", tab.Items.Count)
            : tab.IsRecursiveSearch ? L.F("검색 결과 {0:N0}개", tab.Items.Count)
            : L.F("항목 {0:N0}개", tab.Items.Count);

        var selected = tab.SelectedItems.Where(i => !i.IsPlaceholder).ToList();
        if (selected.Count == 0)
        {
            SelectionText = string.Empty;
        }
        else
        {
            var files = selected.Where(i => !i.IsDirectory).ToList();
            SelectionText = files.Count > 0
                ? L.F("{0:N0}개 선택 · {1}", selected.Count, Formatting.Size(files.Sum(f => f.Size)))
                : L.F("{0:N0}개 선택", selected.Count);
        }

        HiddenText = tab.HiddenCount > 0 ? L.F("필터로 {0:N0}개 숨김", tab.HiddenCount) : string.Empty;
        _ = UpdateFreeSpaceAsync(tab.Path);
    }

    private async Task UpdateFreeSpaceAsync(string path)
    {
        var root = path.Length > 0 ? Path.GetPathRoot(path) : null;
        if (string.Equals(root, _freeSpaceRoot, StringComparison.OrdinalIgnoreCase)) return;
        _freeSpaceRoot = root;
        _freeSpaceCts?.Cancel();
        var cts = _freeSpaceCts = new CancellationTokenSource();
        if (string.IsNullOrEmpty(root))
        {
            FreeSpaceText = string.Empty;
            return;
        }

        try
        {
            var free = await Task.Run(() => new DriveInfo(root).AvailableFreeSpace, cts.Token);
            if (!cts.IsCancellationRequested) FreeSpaceText = L.F("여유 공간 {0}", Formatting.Size(free));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (!cts.IsCancellationRequested) FreeSpaceText = string.Empty;
        }
    }

    // ── 도우미 ──────────────────────────────────────────────────────

    private async Task RefreshAfterChangeAsync(TabViewModel tab, IReadOnlyCollection<string> select)
    {
        if (IsCompareMode) await Compare.RunAsync(clearCache: true, select: select.Count > 0 ? select : null, keepSelection: select.Count == 0);
        else await tab.LoadAsync(select.Count > 0 ? select : tab.SelectedItems.Select(i => i.Name).ToList());
    }

    /// <summary>
    /// 진행률을 앱 안에 표시하며 복사/이동하고 실행 취소를 기록한다.
    /// 대상에 새로 생긴 최상위 항목만 되돌린다 (병합되거나 덮어쓴 기존 항목은 원래 내용을 복구할 수 없으므로 제외).
    /// </summary>
    private async Task<bool> TransferAsync(IReadOnlyList<string> sources, string destination, bool move)
    {
        var result = move
            ? await MoveAsync(sources, destination)
            : await _transfers.TransferAsync(TransferKind.Copy, sources, destination);
        return RecordUndo(result, destination, move);
    }

    /// <summary>
    /// 이동. 옮길 폴더(와 옮겨 갈 자리) 안을 보고 있는 탭은 그동안 변경 감시를 멈춘다:
    /// 앱 자신의 감시가 폴더를 붙잡고 있으면 이동이 거부되어 원본이 그대로 남는다.
    /// </summary>
    private async Task<TransferResult> MoveAsync(IReadOnlyList<string> sources, string destination)
    {
        var roots = sources.Concat(sources.Select(s => Path.Combine(destination, Path.GetFileName(Path.TrimEndingDirectorySeparator(s))))).ToList();
        var tabs = Left.Tabs.Concat(Right.Tabs).Where(t => !t.IsThisPc && roots.Any(r => PathNames.IsSameOrChildOf(t.Path, r))).ToList();
        foreach (var tab in tabs) tab.PauseWatching();
        try
        {
            return await _transfers.TransferAsync(TransferKind.Move, sources, destination);
        }
        finally
        {
            foreach (var tab in tabs) tab.ResumeWatching();
        }
    }

    /// <summary>
    /// 비교 모드 복사: 선택 항목 중 반대쪽과 다르고 이쪽이 더 최신인 파일, 반대쪽에 없는 파일·폴더만
    /// 같은 상대 경로로 복사한다 (선택한 폴더는 하위를 비교 기준으로 다시 훑는다).
    /// </summary>
    private async Task<bool> CopyCompareAsync(IReadOnlyList<string> sources, string destination, bool toRight)
    {
        CompareCopyPlan plan;
        try
        {
            plan = await CompareCopyPlanner.BuildAsync(sources, destination, _ctx.Filter, Compare.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _ctx.Dialogs.ShowError(ex.Message);
            return false;
        }

        // 반대쪽이 더 최신이거나 수정 시각이 같아 건너뛸 파일이 있으면 목록을 보여 주고 덮어쓸 파일을 고르게 한다 (기본은 건너뛰기)
        OverwriteBackup? backup = null;
        var skipped = plan.NotNewer + plan.NotNewerLinks;
        if (plan.NotNewer > 0)
        {
            var decision = _ctx.Dialogs.AskForceCopy(plan, destination, toRight);
            switch (decision.Choice)
            {
                case ForceCopyChoice.Cancel:
                    return false;
                case ForceCopyChoice.Force when decision.Selected.Count > 0:
                    // 덮어쓸 파일의 원래 내용은 백업해 두고 실행 취소 때 되돌린다
                    OverwriteBackup.Purge(SideBySide.Core.AppPaths.OverwriteBackupDir, BackupRetention);
                    backup = new OverwriteBackup(SideBySide.Core.AppPaths.OverwriteBackupDir, decision.Selected.Select(f => f.Target));
                    plan = plan.WithForced(decision.Selected);
                    skipped = plan.NotNewer + plan.NotNewerLinks;
                    break;
                default:
                    if (plan.IsEmpty) return false;
                    break;
            }
        }

        if (plan.IsEmpty)
        {
            ShowNotice(skipped > 0
                ? L.F("복사할 파일이 없습니다. 다른 파일 {0}개는 반대쪽이 더 최신이거나 수정 시각이 같아 건너뜁니다.", skipped)
                : L.T("복사할 파일이 없습니다. 선택한 항목이 반대쪽과 같습니다."));
            return false;
        }

        var result = await _transfers.CopyCompareAsync(plan, destination, backup);
        backup?.DeleteIfEmpty();
        if (!result.Cancelled && skipped > 0)
            ShowNotice(L.F("반대쪽이 더 최신이거나 수정 시각이 같은 다른 파일 {0}개는 건너뛰었습니다.", skipped));
        return RecordUndo(result, destination, move: false, backup);
    }

    /// <summary>강제 복사 백업을 보관하는 기간 (실행 취소 기록은 앱을 닫으면 사라지므로 넉넉히).</summary>
    private static readonly TimeSpan BackupRetention = TimeSpan.FromDays(7);

    /// <summary>
    /// 실행 취소를 기록한다. 대상에 새로 생긴 최상위 항목은 휴지통으로 되돌리고,
    /// 강제 복사로 덮어쓴 파일(<paramref name="backup"/>)은 백업해 둔 원래 내용으로 되돌린다.
    /// 그 밖에 병합되거나 덮어쓴 기존 항목은 원래 내용이 없으므로 제외한다.
    /// </summary>
    private bool RecordUndo(TransferResult result, string destination, bool move, OverwriteBackup? backup = null)
    {
        var created = result.Items.Where(i => i.CreatedNew).ToList();
        var restorable = backup is { Entries.Count: > 0 } ? backup : null;
        if (created.Count > 0 || restorable is not null)
        {
            if (move)
            {
                _undo.Push(L.F("이동 ({0}개)", created.Count), async () =>
                {
                    var all = true;
                    foreach (var group in created.GroupBy(i => Path.GetDirectoryName(i.Source)!, StringComparer.OrdinalIgnoreCase))
                    {
                        var back = await MoveAsync(group.Select(i => i.Destination).ToList(), group.Key);
                        all &= !back.Cancelled && back.Errors.Count == 0;
                    }

                    return all;
                });
            }
            else
            {
                var copies = created.Select(i => i.Destination).ToList();
                var count = copies.Count + (restorable?.Entries.Count ?? 0);
                _undo.Push(L.F("복사 ({0}개)", count), async () =>
                {
                    var ok = true;
                    if (restorable is not null)
                    {
                        var failed = await Task.Run(restorable.Restore);
                        ok = failed.Count == 0;
                    }

                    if (copies.Count > 0)
                    {
                        ok &= await _transfers.RunIndeterminateAsync(L.F("복사 취소 · {0:N0}개", copies.Count), destination,
                            () => _ctx.FileOperations.DeleteAsync(copies, permanent: false));
                    }

                    return ok;
                });
            }
        }

        return !result.Cancelled && result.Items.Count > 0;
    }

    private async Task UndoAsync()
    {
        var result = await _undo.UndoAsync();
        if (result is null)
        {
            ShowNotice(L.T("실행 취소할 작업이 없습니다."));
            return;
        }

        ShowNotice(result.Value.Succeeded
            ? L.F("실행 취소: {0}", result.Value.Description)
            : L.F("실행 취소하지 못했습니다: {0} (항목이 바뀌었거나 휴지통에 없습니다)", result.Value.Description));

        if (IsCompareMode)
        {
            await Compare.RunAsync(clearCache: true, keepSelection: true);
        }
        else
        {
            await ActiveTab.RefreshAsync();
            if (IsRightPaneVisible) await OtherPane.ActiveTab.RefreshAsync();
        }
    }

    // ── 작업 진행률 표시 (주소 표시줄 · 작업 표시줄) ──────────────────

    private void OnOperationsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (OperationViewModel op in e.NewItems) op.PropertyChanged += OnOperationPropertyChanged;
        if (e.OldItems is not null)
            foreach (OperationViewModel op in e.OldItems) op.PropertyChanged -= OnOperationPropertyChanged;
        UpdateOperationIndicators();
    }

    private void OnOperationPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OperationViewModel.Fraction) or nameof(OperationViewModel.IsDone) or nameof(OperationViewModel.IsIndeterminate))
            UpdateOperationIndicators();
    }

    /// <summary>대상 폴더를 보고 있는 탭의 주소 표시줄과 Windows 작업 표시줄에 진행률을 반영.</summary>
    private void UpdateOperationIndicators()
    {
        var active = Operations.Where(o => !o.IsDone).ToList();
        foreach (var tab in Left.Tabs.Concat(Right.Tabs))
        {
            var op = active.LastOrDefault(o => o.DestinationDirectory is { } d && string.Equals(
                Path.TrimEndingDirectorySeparator(d), Path.TrimEndingDirectorySeparator(tab.Path), StringComparison.OrdinalIgnoreCase));
            tab.OperationProgress = op is null ? -1 : op.IsIndeterminate ? 1 : op.Fraction;
            tab.OperationIndeterminate = op?.IsIndeterminate == true;
        }

        if (active.Count == 0)
        {
            TaskbarState = TaskbarItemProgressState.None;
            TaskbarProgress = 0;
        }
        else if (active.All(o => o.IsIndeterminate))
        {
            TaskbarState = TaskbarItemProgressState.Indeterminate;
        }
        else
        {
            TaskbarState = TaskbarItemProgressState.Normal;
            TaskbarProgress = active.Where(o => !o.IsIndeterminate).Average(o => o.Fraction);
        }
    }

    // ── USB 장치 안전하게 제거 ──────────────────────────────────────

    public bool IsEjectable(string root) => _drives.IsEjectable(root);

    public async Task EjectAsync(string root)
    {
        root = Path.GetPathRoot(root) ?? root;
        var label = root.TrimEnd('\\');
        if (_transfers.IsBusy && !_ctx.Dialogs.Confirm(L.T("진행 중인 파일 작업이 있습니다. 그래도 꺼낼까요?"), L.T("장치 꺼내기"))) return;

        // 이 앱이 드라이브를 잡고 있으면(파일 감시, 미리보기) "사용 중"으로 실패하므로 먼저 놓는다
        Preview.Clear();
        foreach (var tab in Left.Tabs.Concat(Right.Tabs).Where(t => IsOnDrive(t.Path, root)).ToList())
            await tab.NavigateAsync(TabViewModel.ThisPc);

        ShowNotice(L.F("{0} 꺼내는 중…", label));
        var ok = await _drives.EjectAsync(root);
        ShowNotice(ok
            ? L.F("{0} 장치를 안전하게 제거할 수 있습니다.", label)
            : L.F("{0} 장치를 꺼내지 못했습니다. 다른 프로그램이 사용 중인지 확인하세요.", label));
        await OnDevicesChangedAsync();
    }

    /// <summary>장치 연결/분리(WM_DEVICECHANGE) 시: 드라이브 목록 갱신, 사라진 드라이브를 보던 탭은 "내 PC"로.</summary>
    public async Task OnDevicesChangedAsync()
    {
        await Sidebar.RefreshDrivesAsync();
        foreach (var tab in Left.Tabs.Concat(Right.Tabs).ToList())
        {
            if (tab.IsThisPc)
            {
                if (tab.HasLoaded && !tab.IsCompareView) await tab.LoadAsync();
            }
            else if (!Directory.Exists(Path.GetPathRoot(tab.Path)))
            {
                await tab.NavigateAsync(TabViewModel.ThisPc);
            }
        }
    }

    private static bool IsOnDrive(string path, string root)
        => path.Length > 0 && string.Equals(Path.GetPathRoot(path), root, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 앱이 직접 처리하는 셸 동사. 우클릭 메뉴는 폴더 창(셸 사이트) 없이 띄우므로, 셸에 맡기면
    /// 새로 만든 항목을 고르고 이름을 바꾸는 단계가 동작하지 않는다 (새로 만들기 → 폴더가 오류를 내거나 이름 바꾸기가 시작되지 않음).
    /// </summary>
    private bool HandleShellVerb(string verb)
    {
        if (verb.Equals("rename", StringComparison.OrdinalIgnoreCase))
        {
            Rename();
            return true;
        }

        if (verb.Equals("NewFolder", StringComparison.OrdinalIgnoreCase))
        {
            CreateNew(folder: true);
            return true;
        }

        return false;
    }

    /// <summary>셸 호출 실패를 오류 대화상자로.</summary>
    private void Run(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            _ctx.Dialogs.ShowError(ex.Message);
        }
    }
}
