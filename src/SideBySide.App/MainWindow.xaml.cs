using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using SideBySide.App.Commands;
using SideBySide.App.Infrastructure;
using SideBySide.App.Modules;
using SideBySide.App.Services;
using SideBySide.App.ViewModels;
using SideBySide.App.Views;
using SideBySide.Core.Settings;
using SideBySide.Shell.Services;
using SideBySide.Core.Localization;

namespace SideBySide.App;

/// <summary>
/// 메인 창. 코드 비하인드는 순수 UI 동작만 담당한다:
/// 사용자 지정 제목 표시줄, 창 위치 저장/복원, 열 너비(탐색 창/오른쪽 창/미리보기) 표시 전환, 비교 모드 스크롤 동기화.
/// </summary>
public partial class MainWindow : Window
{
    private const int WM_DEVICECHANGE = 0x0219;
    private const int WM_HOTKEY = 0x0312;
    private const int DBT_DEVICEARRIVAL = 0x8000;
    private const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

    private readonly AppSettings _settings;
    private readonly System.Windows.Threading.DispatcherTimer _deviceTimer;
    private bool _syncingScroll;

    /// <summary>오른쪽 열에 지금 보이는 것 (너비를 각각 따로 기억).</summary>
    private enum SideColumn
    {
        None,
        Preview,
        Tools,
    }

    private SideColumn _side;
    private (bool Dual, bool Vertical) _paneLayout = (false, false);
    private bool _resetPaneSizes = true;

    public MainWindow(MainViewModel viewModel, AppSettings settings, CommandHost commands)
    {
        _settings = settings;
        ViewModel = viewModel;
        InitializeComponent();
        DataContext = viewModel;

        commands.BindKeys(this, CommandScope.Global);
        LeftPane.Main = viewModel;
        RightPane.Main = viewModel;
        DiffView.Commands = commands;

        if (AutomationMode.IsOn) AutomationMode.PlaceOffscreen(this);
        else RestorePlacement();
        UpdateColumns();

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Tools.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ModuleManager.HasPanelTools)) UpdateColumns();
        };
        viewModel.FocusPaneRequested += (_, pane) => PaneView(pane).FocusList();
        viewModel.FocusAddressRequested += (_, pane) => PaneView(pane).FocusAddress();
        viewModel.FocusSearchRequested += (_, pane) => PaneView(pane).FocusSearch();
        viewModel.ContextMenuRequested += (_, pane) => PaneView(pane).ShowContextMenuForSelection();
        viewModel.OpenShortcutChanged += (_, _) => RegisterOpenShortcut();
        PreviewMouseDown += OnPreviewMouseDown;
        PreviewKeyDown += OnSwitcherPreviewKeyDown;
        PreviewKeyDown += OnPaneArrowPreviewKeyDown;
        PreviewKeyUp += OnSwitcherPreviewKeyUp;
        Deactivated += (_, _) => ViewModel.CloseSpaceSwitcher(); // 다른 창으로 가면 Alt를 놓는 순간을 받을 수 없다

        LeftPane.VerticalScrolled += (_, offset) => SyncScroll(RightPane, offset);
        RightPane.VerticalScrolled += (_, offset) => SyncScroll(LeftPane, offset);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowTheming.SetRoundCorners(hwnd);
            HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
            RegisterOpenShortcut();
            Closed += (_, _) => GlobalHotkey.Unregister(hwnd);
        };
        _deviceTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _deviceTimer.Tick += (_, _) =>
        {
            _deviceTimer.Stop();
            _ = ViewModel.OnDevicesChangedAsync();
        };
        StateChanged += (_, _) => UpdateMaximizedState();
        Closing += OnClosing;
        Loaded += (_, _) => LeftPane.FocusList();
    }

    public MainViewModel ViewModel { get; }

    private FilePane PaneView(PaneViewModel pane) => ReferenceEquals(pane, ViewModel.Left) ? LeftPane : RightPane;

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.IsSidebarVisible):
            case nameof(MainViewModel.IsRightPaneVisible):
            case nameof(MainViewModel.ShowPreview):
                UpdateColumns();
                break;
            case nameof(MainViewModel.IsDualPane):
            case nameof(MainViewModel.IsVerticalSplit):
                // 두 창을 켜거나 배치를 바꾸면 두 창을 같은 크기로 시작
                _resetPaneSizes = true;
                UpdateColumns();
                break;
            case nameof(MainViewModel.IsDiffOpen):
                if (ViewModel.IsDiffOpen) Dispatcher.BeginInvoke(DiffView.FocusContent);
                break;
            case nameof(MainViewModel.ActiveSpace):
                // 칩이 많아 가려져 있으면 활성 Space 칩이 보이게 스크롤
                Dispatcher.BeginInvoke(() =>
                {
                    if (SpaceStrip.ItemContainerGenerator.ContainerFromItem(ViewModel.ActiveSpace) is FrameworkElement chip) chip.BringIntoView();
                }, System.Windows.Threading.DispatcherPriority.Loaded);
                break;
        }
    }

    private void UpdateColumns()
    {
        var vm = ViewModel;

        if (vm.IsSidebarVisible)
        {
            if (SidebarColumn.Width.Value == 0) SidebarColumn.Width = new GridLength(Math.Max(140, _settings.SidebarWidth));
        }
        else if (SidebarColumn.Width.Value > 0)
        {
            _settings.SidebarWidth = SidebarColumn.ActualWidth;
            SidebarColumn.Width = new GridLength(0);
        }

        SidebarSplitter.Visibility = vm.IsSidebarVisible ? Visibility.Visible : Visibility.Collapsed;

        UpdatePaneLayout();

        // 오른쪽 열: 열린 도구가 있으면 도구 패널, 아니면 미리보기 (너비는 각자 저장)
        var side = vm.Tools.HasPanelTools ? SideColumn.Tools : vm.ShowPreview ? SideColumn.Preview : SideColumn.None;
        if (side != _side)
        {
            RememberSideWidth();
            PreviewColumn.Width = side switch
            {
                SideColumn.Tools => new GridLength(Math.Max(300, _settings.ToolPanelWidth)),
                SideColumn.Preview => new GridLength(Math.Max(200, _settings.PreviewWidth)),
                _ => new GridLength(0),
            };
            PreviewColumn.MinWidth = side == SideColumn.Tools ? 300 : 0;
            _side = side;
        }

        PreviewPane.Visibility = side == SideColumn.Preview ? Visibility.Visible : Visibility.Collapsed;
        ToolPanel.Visibility = side == SideColumn.Tools ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = side == SideColumn.None ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 두 창 배치. 가로 모드는 왼쪽·오른쪽 창을 열로, 세로 모드는 위·아래 행으로 놓는다 (왼쪽 창이 위).
    /// 쓰지 않는 방향의 칸은 0으로 접고, 배치가 바뀌었을 때만 두 창 크기를 같게 되돌린다(사용자가 끌어 둔 비율 유지).
    /// </summary>
    private void UpdatePaneLayout()
    {
        var dual = ViewModel.IsRightPaneVisible;
        var vertical = dual && ViewModel.IsVerticalSplit;
        var layout = (dual, vertical);
        var star = new GridLength(1, GridUnitType.Star);
        var none = new GridLength(0);

        if (_resetPaneSizes || layout != _paneLayout)
        {
            LeftColumn.Width = star;
            TopRow.Height = star;
            RightColumn.Width = dual && !vertical ? star : none;
            BottomRow.Height = vertical ? star : none;
            _resetPaneSizes = false;
            _paneLayout = layout;
        }

        PaneSplitColumn.Width = dual && !vertical ? GridLength.Auto : none;
        PaneSplitRow.Height = vertical ? GridLength.Auto : none;
        LeftColumn.MinWidth = RightColumn.MinWidth = dual && !vertical ? 240 : 0;
        TopRow.MinHeight = BottomRow.MinHeight = vertical ? 120 : 0; // 창 최소 높이(420)에서도 두 칸이 다 들어가게
        PanesColumn.MinWidth = dual && !vertical ? 480 : 240;

        Grid.SetRow(PaneSplitter, vertical ? 1 : 0);
        Grid.SetColumn(PaneSplitter, vertical ? 0 : 1);
        Grid.SetRow(RightPane, vertical ? 2 : 0);
        Grid.SetColumn(RightPane, vertical ? 0 : 2);
        PaneSplitter.Style = (Style)FindResource(vertical ? "Splitter.Rows" : "Splitter");
        RightPane.Visibility = PaneSplitter.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        UpdatePaneDirectionTexts(vertical);
    }

    /// <summary>두 창 복사·이동·맞바꾸기 단추의 화살표와 도움말을 배치(좌우/위아래)에 맞춘다.</summary>
    private void UpdatePaneDirectionTexts(bool vertical)
    {
        CopyToRightGlyph.Text = MoveToRightGlyph.Text = vertical ? "\uE74B" : "\uE72A";
        CopyToLeftGlyph.Text = MoveToLeftGlyph.Text = vertical ? "\uE74A" : "\uE72B";
        SwapPanesButton.Content = vertical ? "\uE8CB" : "\uE8AB";

        CopyToRightButton.ToolTip = DirectionTip(CommandIds.CopyToRight, vertical ? L.T("아래 창으로 복사") : L.T("오른쪽 창으로 복사"), vertical);
        CopyToLeftButton.ToolTip = DirectionTip(CommandIds.CopyToLeft, vertical ? L.T("위 창으로 복사") : L.T("왼쪽 창으로 복사"), vertical);
        MoveToRightButton.ToolTip = DirectionTip(CommandIds.MoveToRight, vertical ? L.T("아래 창으로 이동") : L.T("오른쪽 창으로 이동"), vertical);
        MoveToLeftButton.ToolTip = DirectionTip(CommandIds.MoveToLeft, vertical ? L.T("위 창으로 이동") : L.T("왼쪽 창으로 이동"), vertical);
        SwapPanesButton.ToolTip = DirectionTip(CommandIds.SwapPanes, vertical ? L.T("위아래 창 바꾸기") : L.T("좌우 창 바꾸기"), vertical: false);
    }

    /// <summary>"아래 창으로 복사 (Ctrl+Right, Ctrl+Down)" — 세로 모드에서는 ←/→ 대신 쓸 수 있는 ↑/↓ 단축키도 함께 적는다.</summary>
    private static string DirectionTip(string commandId, string title, bool vertical)
    {
        var def = CommandRegistry.Get(commandId);
        var gestures = new List<string>();
        if (def.Gesture.Length > 0) gestures.Add(def.Gesture);
        if (vertical && VerticalKey(def.Key) is { } alt) gestures.Add(CommandDefinition.FormatGesture(alt, def.Modifiers));
        return gestures.Count > 0 ? $"{title} ({string.Join(", ", gestures)})" : title;
    }

    /// <summary>세로 모드에서 ←/→ 방향 단축키 대신 받을 ↑/↓ 키.</summary>
    private static Key? VerticalKey(Key key) => key switch
    {
        Key.Right => Key.Down,
        Key.Left => Key.Up,
        _ => null,
    };

    /// <summary>
    /// 세로 모드: 반대쪽 창 복사·이동 단축키(기본 Ctrl+→/←, Ctrl+Shift+→/←)를 ↓/↑로도 받는다 (아래 창 = 오른쪽 창).
    /// 파일 목록이 Ctrl+↓/↑를 먼저 써 버리므로 미리 가로챈다. 입력란·파일 비교 화면에서는 그대로 둔다.
    /// </summary>
    private void OnPaneArrowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (HandlePaneArrowKey(e.Key, Keyboard.Modifiers)) e.Handled = true;
    }

    /// <summary>세로 모드 ↓/↑ 단축키 처리. 처리했으면 true (명령을 지금 쓸 수 없어도 목록이 키를 다시 쓰지 않게 true).</summary>
    internal bool HandlePaneArrowKey(Key key, ModifierKeys modifiers)
    {
        var vm = ViewModel;
        if (!vm.IsVerticalDual || vm.IsDiffOpen || vm.IsSwitcherOpen || key is not (Key.Down or Key.Up)) return false;

        foreach (var id in new[] { CommandIds.CopyToRight, CommandIds.CopyToLeft, CommandIds.MoveToRight, CommandIds.MoveToLeft })
        {
            var def = CommandRegistry.Get(id);
            if (def.Modifiers == ModifierKeys.None || def.Modifiers != modifiers || VerticalKey(def.Key) != key) continue;
            if (vm.Commands[id].CanExecute(null)) vm.Commands[id].Execute(null);
            return true;
        }

        return false;
    }

    private void RememberSideWidth()
    {
        if (PreviewColumn.ActualWidth <= 0) return;
        if (_side == SideColumn.Tools) _settings.ToolPanelWidth = PreviewColumn.ActualWidth;
        else if (_side == SideColumn.Preview) _settings.PreviewWidth = PreviewColumn.ActualWidth;
    }

    private void SyncScroll(FilePane target, double offset)
    {
        if (_syncingScroll || !ViewModel.IsCompareMode) return;
        _syncingScroll = true;
        try { target.ScrollToVerticalOffset(offset); }
        finally { _syncingScroll = false; }
    }

    /// <summary>USB 장치 연결/분리 감지 → 드라이브 목록 갱신 (연속 알림은 묶어서 한 번만).</summary>
    /// <summary>마우스 추가 버튼: 뒤로(XButton1) / 앞으로(XButton2). 마우스가 있는 창의 탭에 적용한다.</summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        e.Handled = true;
        if (ViewModel.IsDiffOpen) return; // 파일 비교 화면에는 탐색 기록이 없다

        var pane = VisualTree.FindAncestor<FilePane>(e.OriginalSource)?.DataContext as PaneViewModel ?? ViewModel.ActivePane;
        ViewModel.GoHistory(pane, back: e.ChangedButton == MouseButton.XButton1);
    }

    /// <summary>앱 전역 단축키로 창을 앞으로 가져온다 (앱이 실행 중일 때만 동작).</summary>
    private void RegisterOpenShortcut()
    {
        if (AutomationMode.IsOn) return; // 자동화 인스턴스는 사용자의 전역 단축키를 빼앗지 않는다
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        GlobalHotkey.Unregister(hwnd);

        // 앱이 꺼져 있어도 쓰는 설정이면 백그라운드 에이전트가 키를 갖는다 (같은 키는 한 곳만 등록 가능)
        if (HotkeyAgent.IsEnabled)
        {
            try
            {
                HotkeyAgent.EnsureRunning(_settings.OpenShortcut);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                ViewModel.ShowNotice(L.T("단축키 백그라운드 실행을 시작하지 못했습니다: ") + ex.Message);
            }

            return;
        }

        var (modifiers, key) = HotkeyAgent.KeysFor(_settings.OpenShortcut);
        if (!GlobalHotkey.Register(hwnd, modifiers, key))
            ViewModel.ShowNotice(L.T("창 열기 단축키를 등록하지 못했습니다. 다른 프로그램이 같은 키를 쓰고 있을 수 있습니다."));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == GlobalHotkey.Id)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_DEVICECHANGE && (wParam.ToInt32() == DBT_DEVICEARRIVAL || wParam.ToInt32() == DBT_DEVICEREMOVECOMPLETE))
        {
            _deviceTimer.Stop();
            _deviceTimer.Start();
        }

        return IntPtr.Zero;
    }

    // ── 창 위치 ─────────────────────────────────────────────────────

    private void RestorePlacement()
    {
        var p = _settings.Window;
        Width = Math.Max(MinWidth, p.Width);
        Height = Math.Max(MinHeight, p.Height);

        var onScreen = !double.IsNaN(p.Left) && !double.IsNaN(p.Top)
                       && p.Left >= SystemParameters.VirtualScreenLeft - 50
                       && p.Top >= SystemParameters.VirtualScreenTop - 50
                       && p.Left + 100 <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth
                       && p.Top + 50 <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;
        if (onScreen)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = p.Left;
            Top = p.Top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (p.Maximized) WindowState = WindowState.Maximized;
        SidebarColumn.Width = new GridLength(_settings.ShowSidebar ? Math.Max(140, _settings.SidebarWidth) : 0);
    }

    private void SavePlacement()
    {
        if (AutomationMode.IsOn) return; // 화면 밖 위치를 기억하지 않는다
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        _settings.Window = new WindowPlacement
        {
            Left = bounds.Left,
            Top = bounds.Top,
            Width = bounds.Width,
            Height = bounds.Height,
            Maximized = WindowState == WindowState.Maximized,
        };
        if (SidebarColumn.ActualWidth > 0) _settings.SidebarWidth = SidebarColumn.ActualWidth;
        RememberSideWidth();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!ViewModel.CanClose())
        {
            e.Cancel = true;
            return;
        }

        SavePlacement();
        ViewModel.Tools.Dispose(); // 모듈 창 위치·데이터를 설정에 남기고 소켓·작업자를 정리 (설정 저장 전)
        ViewModel.SaveState();
    }

    // ── 제목 표시줄 ─────────────────────────────────────────────────

    private void UpdateMaximizedState()
    {
        var maximized = WindowState == WindowState.Maximized;

        // WindowChrome 창은 최대화 시 화면 밖으로 테두리만큼 넘치므로 안쪽 여백으로 보정
        RootBorder.Margin = maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
        MaxButton.Content = maximized ? "" : "";
        MaxButton.ToolTip = maximized ? L.T("이전 크기로 복원") : L.T("최대화");
    }

    private void OnMinimize(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void OnNewMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = NewButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        menu.Items.Add(MenuItemFor(CommandIds.NewFolder, ""));
        menu.Items.Add(MenuItemFor(CommandIds.NewTextFile, ""));
        menu.IsOpen = true;
    }

    /// <summary>도구 모듈 메뉴: 켜진 모듈만. 현재 선택을 대상으로 연다.</summary>
    private void OnToolsMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ToolsButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var module in ViewModel.Tools.EnabledModules)
        {
            var def = CommandRegistry.Get(module.CommandId);
            var item = new MenuItem
            {
                Header = module.Title,
                InputGestureText = def.Gesture,
                Command = ViewModel.Commands[module.CommandId],
                Icon = new TextBlock { Text = module.Glyph, Style = (Style)FindResource("Glyph") },
                ToolTip = module.Description,
            };
            System.Windows.Automation.AutomationProperties.SetAutomationId(item, "Tool." + module.Id); // UI 자동화 드라이버용
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem
        {
            Header = L.T("모듈 설정…"),
            Command = ViewModel.Commands[CommandIds.OpenSettings],
            Icon = new TextBlock { Text = SideBySide.Modules.Glyphs.Settings, Style = (Style)FindResource("Glyph") },
        });
        menu.IsOpen = true;
    }

    private void OnViewMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ViewButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var (id, mode) in new[]
                 {
                     (CommandIds.ViewLargeIcons, ViewMode.LargeIcons),
                     (CommandIds.ViewMediumIcons, ViewMode.MediumIcons),
                     (CommandIds.ViewDetails, ViewMode.Details),
                 })
        {
            menu.Items.Add(MenuItemFor(id, ViewModel.ViewMode == mode ? "\uE73E" : string.Empty));
        }

        // 탭 표시줄 위치 (두 창 공통)
        menu.Items.Add(new Separator());
        var placement = new MenuItem { Header = L.T("탭 위치") };
        foreach (var (value, text) in new[] { (TabPlacement.Top, L.T("위")), (TabPlacement.Left, L.T("왼쪽")), (TabPlacement.Right, L.T("오른쪽")) })
        {
            var item = new MenuItem { Header = text, IsChecked = ViewModel.TabPlacement == value };
            item.Click += (_, _) => ViewModel.TabPlacement = value;
            placement.Items.Add(item);
        }

        menu.Items.Add(placement);
        menu.IsOpen = true;
    }

    // ── Space 전환 목록 (Alt+S) ─────────────────────────────────────

    /// <summary>목록이 열려 있는 동안 키: S/→/Tab 다음, Shift+S/←/Shift+Tab 이전, Enter 확정, Esc 취소. 나머지 키는 막는다 (Alt+Tab처럼).</summary>
    private void OnSwitcherPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (!vm.IsSwitcherOpen) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var shift = (vm.HeldModifiers() & ModifierKeys.Shift) != 0;
        switch (key)
        {
            case Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin:
                return; // 수정 키 자체는 그대로
            case Key.S or Key.Tab:
                vm.MoveSpaceSwitcher(shift ? -1 : 1);
                break;
            case Key.Right or Key.Down:
                vm.MoveSpaceSwitcher(1);
                break;
            case Key.Left or Key.Up:
                vm.MoveSpaceSwitcher(-1);
                break;
            case Key.Enter:
                vm.CommitSpaceSwitcher();
                break;
            case Key.Escape:
                vm.CloseSpaceSwitcher();
                break;
        }

        e.Handled = true;
    }

    /// <summary>목록을 연 수정 키(Alt 등)를 모두 놓으면 고른 Space로 전환.</summary>
    private void OnSwitcherPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var vm = ViewModel;
        if (!vm.IsSwitcherOpen) return;
        if ((vm.HeldModifiers() & (ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Windows)) != ModifierKeys.None) return;
        vm.CommitSpaceSwitcher();
        e.Handled = true;
    }

    private void OnSpaceSwitcherItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SpaceItemViewModel space }) ViewModel.CommitSpaceSwitcher(space);
        e.Handled = true;
    }

    private void OnSpaceSwitcherPanelClick(object sender, MouseButtonEventArgs e) => e.Handled = true; // 목록 안 빈 곳은 닫지 않음

    private void OnSpaceSwitcherBackdropClick(object sender, MouseButtonEventArgs e)
    {
        ViewModel.CloseSpaceSwitcher();
        e.Handled = true;
    }

    // ── Space 칩 ────────────────────────────────────────────────────

    private void OnSpaceStripWheel(object sender, MouseWheelEventArgs e)
    {
        SpaceScroller.ScrollToHorizontalOffset(SpaceScroller.HorizontalOffset - e.Delta / 2.0);
        e.Handled = true;
    }

    /// <summary>모든 Space 목록 (칩이 가려졌을 때도 고를 수 있게) + 새로 만들기·관리.</summary>
    private void OnSpaceMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SpaceMenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var index = 0;
        foreach (var space in ViewModel.Spaces)
        {
            index++;
            var item = new MenuItem
            {
                Header = space.Name,
                IsChecked = space.IsActive,
                InputGestureText = index <= CommandIds.SpaceSlots ? CommandRegistry.Get(CommandIds.SwitchSpace(index)).Gesture : string.Empty,
                Icon = GlyphIcon(space.Glyph),
                ToolTip = space.ToolTip,
            };
            var target = space;
            item.Click += (_, _) => ViewModel.SwitchSpace(target);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(CommandIds.NewSpace, "\uE710"));
        menu.Items.Add(MenuItemFor(CommandIds.RenameSpace, "\uE8AC"));
        menu.Items.Add(MenuItemFor(CommandIds.DuplicateSpace, "\uE8C8"));
        menu.Items.Add(MenuItemFor(CommandIds.DeleteSpace, "\uE74D"));
        menu.IsOpen = true;
    }

    /// <summary>칩 우클릭: 그 Space의 이름·아이콘·순서·삭제.</summary>
    private void OnSpaceChipRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SpaceItemViewModel space } chip) return;
        e.Handled = true;
        ShowSpaceMenu(chip, space);
    }

    /// <summary>칩 키보드: 메뉴 키·Shift+F10 = 메뉴, F2 = 이름 바꾸기, Delete = 삭제, Alt+Shift+←/→ = 순서 이동.</summary>
    private void OnSpaceChipKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SpaceItemViewModel space } chip) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if (key == Key.Apps || (key == Key.F10 && modifiers == ModifierKeys.Shift))
        {
            ShowSpaceMenu(chip, space);
        }
        else if (key == Key.F2 && modifiers == ModifierKeys.None)
        {
            ViewModel.RenameSpace(space);
        }
        else if (key == Key.Delete && modifiers == ModifierKeys.None)
        {
            ViewModel.DeleteSpace(space);
        }
        else if (key is Key.Left or Key.Right && modifiers == (ModifierKeys.Alt | ModifierKeys.Shift))
        {
            ViewModel.MoveSpace(space, key == Key.Left ? -1 : 1);
            FocusSpaceChip(space);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    private void FocusSpaceChip(SpaceItemViewModel space)
        => Dispatcher.BeginInvoke(() =>
        {
            if (SpaceStrip.ItemContainerGenerator.ContainerFromItem(space) is DependencyObject container
                && VisualTree.FindDescendant<Button>(container) is { } button)
                button.Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);

    // 칩 끌어 놓기로 순서 바꾸기 (누른 칩에서 시작한 끌기만)
    private (FrameworkElement Chip, Point Start)? _chipDrag;

    private void OnSpaceChipMouseDown(object sender, MouseButtonEventArgs e)
        => _chipDrag = sender is FrameworkElement chip ? (chip, e.GetPosition(this)) : null;

    private void OnSpaceChipMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _chipDrag = null; // 버튼을 뗐으면 끌기 시작점을 버린다
            return;
        }

        if (_chipDrag is not ({ } pressed, var start) || !ReferenceEquals(pressed, sender)
            || sender is not FrameworkElement { DataContext: SpaceItemViewModel space } chip) return;
        var delta = e.GetPosition(this) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _chipDrag = null;
        chip.ReleaseMouseCapture(); // 버튼이 눌린 상태로 남아 놓은 뒤 클릭되지 않도록
        DragDrop.DoDragDrop(chip, new DataObject(typeof(SpaceItemViewModel), space), DragDropEffects.Move);
    }

    private void OnSpaceChipDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(SpaceItemViewModel)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnSpaceChipDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SpaceItemViewModel target }
            || e.Data.GetData(typeof(SpaceItemViewModel)) is not SpaceItemViewModel dragged) return;
        e.Handled = true;
        ViewModel.MoveSpaceTo(dragged, ViewModel.Spaces.IndexOf(target));
    }

    private void ShowSpaceMenu(FrameworkElement chip, SpaceItemViewModel space)
    {
        var vm = ViewModel;
        var menu = new ContextMenu { PlacementTarget = chip, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        menu.Items.Add(SpaceAction(L.T("이름 바꾸기…"), "\uE8AC", () => vm.RenameSpace(space)));

        var icons = new MenuItem { Header = L.T("아이콘"), Icon = GlyphIcon(space.Glyph) };
        var byLayout = new MenuItem { Header = L.T("구성에 맞는 기본 아이콘"), IsChecked = space.Model.Icon.Length == 0 };
        byLayout.Click += (_, _) => vm.SetSpaceIcon(space, string.Empty);
        icons.Items.Add(byLayout);
        icons.Items.Add(new Separator());
        foreach (var glyph in SpaceItemViewModel.IconChoices)
        {
            var choice = new MenuItem
            {
                Header = new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph"), FontSize = 14 },
                IsChecked = space.Model.Icon == glyph,
            };
            choice.Click += (_, _) => vm.SetSpaceIcon(space, glyph);
            icons.Items.Add(choice);
        }

        menu.Items.Add(icons);
        menu.Items.Add(SpaceAction(L.T("복제"), "\uE8C8", () => vm.DuplicateSpace(space)));
        menu.Items.Add(new Separator());
        menu.Items.Add(SpaceAction(L.T("왼쪽으로 이동"), "\uE76B", () => vm.MoveSpace(space, -1), vm.CanMoveSpace(space, -1)));
        menu.Items.Add(SpaceAction(L.T("오른쪽으로 이동"), "\uE76C", () => vm.MoveSpace(space, 1), vm.CanMoveSpace(space, 1)));
        menu.Items.Add(new Separator());
        menu.Items.Add(SpaceAction(L.T("삭제"), "\uE74D", () => vm.DeleteSpace(space), vm.Spaces.Count > 1));
        menu.IsOpen = true;
    }

    private MenuItem SpaceAction(string header, string glyph, Action run, bool enabled = true)
    {
        var item = new MenuItem { Header = header, Icon = GlyphIcon(glyph), IsEnabled = enabled };
        item.Click += (_, _) => run();
        return item;
    }

    private TextBlock GlyphIcon(string glyph) => new() { Text = glyph, Style = (Style)FindResource("Glyph") };

    private MenuItem MenuItemFor(string id, string glyph)
    {
        var def = CommandRegistry.Get(id);
        return new MenuItem
        {
            Header = def.Title,
            InputGestureText = def.Gesture,
            Command = ViewModel.Commands[id],
            Icon = new TextBlock { Text = glyph, Style = (Style)FindResource("Glyph") },
        };
    }
}
