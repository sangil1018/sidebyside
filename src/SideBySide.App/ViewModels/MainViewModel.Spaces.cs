using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SideBySide.Core.Filtering;
using SideBySide.Core.Localization;
using SideBySide.Core.Settings;
using SideBySide.Core.Spaces;

namespace SideBySide.App.ViewModels;

/// <summary>
/// Space(작업 공간): 창 구성 + 좌/우 탭 + 필터·비교 조건 묶음. 항상 하나가 활성이고,
/// 전환할 때 현재 상태를 활성 Space에 기록한 뒤 대상 Space 상태를 불러온다.
/// 떠난 Space의 탭은 실행 중에는 그대로 보관해 돌아오면 기록·정렬·선택이 유지된다.
/// 보관 중인 탭은 폴더 감시를 멈추고, 최근 <see cref="MaxParkedSpaces"/>개 Space만 보관한다.
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>탭을 메모리에 보관해 둘 최근 Space 수. 넘으면 가장 오래 떠나 있던 Space의 탭을 해제한다 (돌아오면 저장된 경로로 다시 만든다).</summary>
    internal const int MaxParkedSpaces = 3;

    private readonly Dictionary<string, ParkedTabs> _parked = [];
    private readonly List<string> _parkOrder = []; // 오래 떠나 있던 순
    private bool _applyingSpace;

    /// <summary>이 창이 마지막으로 설정 파일과 맞춘 Space 내용 (Id → JSON). 여러 창 병합의 기준점.</summary>
    private Dictionary<string, string> _spaceBaseline = [];

    [ObservableProperty]
    private SpaceItemViewModel _activeSpace = null!;

    /// <summary>최근에 쓴 순서의 Space Id (맨 앞이 활성). Alt+S 전환 목록 순서.</summary>
    private readonly List<string> _spaceMru = [];

    /// <summary>Space 전환 목록(Alt+Tab처럼 Alt+S를 누르는 동안 보이는 목록)이 열려 있는지.</summary>
    [ObservableProperty]
    private bool _isSwitcherOpen;

    [ObservableProperty]
    private SpaceItemViewModel? _switcherSelection;

    /// <summary>전환 목록 항목 (최근에 쓴 순서).</summary>
    public ObservableCollection<SpaceItemViewModel> SwitcherItems { get; } = [];

    /// <summary>지금 눌려 있는 수정 키 (테스트가 바꿔 끼운다). 전환 목록은 수정 키를 놓으면 확정된다.</summary>
    internal Func<ModifierKeys> HeldModifiers { get; set; } = () => Keyboard.Modifiers;

    /// <summary>제목 표시줄에 보이는 Space 목록 (설정의 <see cref="AppSettings.Spaces"/>와 같은 순서).</summary>
    public ObservableCollection<SpaceItemViewModel> Spaces { get; } = [];

    /// <summary>활성 Space를 바꾼다. 같은 Space이거나 파일 비교 화면 닫기를 취소하면 그대로 둔다.</summary>
    public void SwitchSpace(SpaceItemViewModel target)
    {
        if (ReferenceEquals(target, ActiveSpace) || !Spaces.Contains(target)) return;
        if (!CloseDiffForModeChange()) return;

        CaptureActiveSpace();
        ApplySpace(target, parkCurrent: true);
        PersistSettings();
    }

    [RelayCommand]
    private void SelectSpace(SpaceItemViewModel? item)
    {
        if (item is not null) SwitchSpace(item);
    }

    public void NewSpace()
    {
        var name = _ctx.Dialogs.Prompt(L.T("새 Space"), L.T("Space 이름"), SpaceSettings.NextName(_ctx.Settings));
        if (string.IsNullOrWhiteSpace(name)) return;
        if (!CloseDiffForModeChange()) return; // 취소하면 Space를 만들지 않는다

        var space = new Space
        {
            Name = name.Trim(),
            Layout = SpaceLayout.Single,
            Left = new PaneState { Tabs = [ActiveTab.Path] },
            Filter = FilterSettings.None,
            Compare = Compare.Options,
            Diff = _ctx.Settings.Diff,
        };
        AddAndSwitch(space);
    }

    public void DuplicateSpace(SpaceItemViewModel item)
    {
        if (!CloseDiffForModeChange()) return;
        var active = ReferenceEquals(item, ActiveSpace);
        if (active) CaptureActiveSpace(); // 복제는 지금 화면 상태 기준
        AddAndSwitch(item.Model.Clone(L.F("{0} 복사본", item.Name)), after: item, captured: active);
    }

    public void RenameSpace(SpaceItemViewModel item)
    {
        var name = _ctx.Dialogs.Prompt(L.T("Space 이름 바꾸기"), L.T("Space 이름"), item.Name);
        if (string.IsNullOrWhiteSpace(name)) return;
        item.Model.Name = name.Trim();
        item.Refresh();
        PersistSettings();
    }

    /// <summary>아이콘을 바꾼다. 빈 문자열이면 창 구성에 맞는 기본 아이콘.</summary>
    public void SetSpaceIcon(SpaceItemViewModel item, string glyph)
    {
        item.Model.Icon = glyph;
        item.Refresh();
        PersistSettings();
    }

    public void MoveSpace(SpaceItemViewModel item, int delta) => MoveSpaceTo(item, Spaces.IndexOf(item) + delta);

    /// <summary>Space를 목록의 <paramref name="index"/> 위치로 옮긴다 (칩 끌어 놓기).</summary>
    public void MoveSpaceTo(SpaceItemViewModel item, int index)
    {
        var from = Spaces.IndexOf(item);
        if (from < 0 || index < 0 || index >= Spaces.Count || index == from) return;
        Spaces.Move(from, index);
        SyncSpaceOrder();
        PersistSettings();
    }

    public void DeleteSpace(SpaceItemViewModel item)
    {
        if (Spaces.Count <= 1)
        {
            _ctx.Dialogs.ShowError(L.T("마지막 Space는 삭제할 수 없습니다."));
            return;
        }

        if (!_ctx.Dialogs.Confirm(L.F("'{0}' Space를 삭제할까요?\n이 Space의 탭과 비교 설정이 함께 사라집니다.", item.Name), L.T("Space 삭제"))) return;

        if (ReferenceEquals(item, ActiveSpace))
        {
            if (!CloseDiffForModeChange()) return;
            var index = Spaces.IndexOf(item);
            var neighbor = Spaces[index + 1 < Spaces.Count ? index + 1 : index - 1];
            ApplySpace(neighbor, parkCurrent: false);
        }
        else
        {
            DropParked(item.Id);
        }

        Spaces.Remove(item);
        SyncSpaceOrder();
        PersistSettings();
    }

    public bool CanMoveSpace(SpaceItemViewModel item, int delta)
    {
        var to = Spaces.IndexOf(item) + delta;
        return to >= 0 && to < Spaces.Count;
    }

    /// <summary>
    /// Alt+S / Alt+Shift+S (ego 브라우저·Windows Alt+Tab 방식).
    /// 수정 키(Alt 등)를 누른 채면 최근 순서 목록을 열거나 다음/이전 항목으로 옮기고, 수정 키를 놓으면 <see cref="CommitSpaceSwitcher"/>.
    /// 메뉴 등 수정 키 없이 실행하면 목록 없이 바로 최근 Space(거꾸로면 가장 오래된 Space)로 간다.
    /// </summary>
    public void StepSpace(int delta)
    {
        if (Spaces.Count < 2) return;
        if (IsSwitcherOpen)
        {
            MoveSpaceSwitcher(delta);
            return;
        }

        var order = SpacesByRecentUse();
        if ((HeldModifiers() & (ModifierKeys.Alt | ModifierKeys.Control | ModifierKeys.Windows)) == ModifierKeys.None)
        {
            SwitchSpace(delta > 0 ? order[1] : order[^1]);
            return;
        }

        foreach (var item in order) SwitcherItems.Add(item);
        SwitcherSelection = delta > 0 ? order[1] : order[^1];
        IsSwitcherOpen = true;
    }

    public void MoveSpaceSwitcher(int delta)
    {
        if (!IsSwitcherOpen || SwitcherItems.Count == 0) return;
        var index = SwitcherSelection is null ? 0 : SwitcherItems.IndexOf(SwitcherSelection);
        SwitcherSelection = SwitcherItems[((index + delta) % SwitcherItems.Count + SwitcherItems.Count) % SwitcherItems.Count];
    }

    /// <summary>전환 목록에서 고른 Space로 전환하고 닫는다 (Alt를 놓았을 때, Enter, 항목 클릭).</summary>
    public void CommitSpaceSwitcher(SpaceItemViewModel? choice = null)
    {
        if (!IsSwitcherOpen) return;
        var target = choice ?? SwitcherSelection;
        CloseSpaceSwitcher();
        if (target is not null && Spaces.Contains(target)) SwitchSpace(target);
    }

    /// <summary>전환하지 않고 닫는다 (Esc, 창을 떠남).</summary>
    public void CloseSpaceSwitcher()
    {
        if (!IsSwitcherOpen) return;
        IsSwitcherOpen = false;
        SwitcherSelection = null;
        SwitcherItems.Clear();
    }

    /// <summary>최근에 쓴 순서 (활성 Space가 맨 앞, 한 번도 안 쓴 Space는 목록 순서로 뒤에).</summary>
    internal List<SpaceItemViewModel> SpacesByRecentUse()
    {
        var byId = Spaces.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var order = _spaceMru.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        order.AddRange(Spaces.Where(i => !order.Contains(i)));
        return order;
    }

    partial void OnSwitcherSelectionChanged(SpaceItemViewModel? oldValue, SpaceItemViewModel? newValue)
    {
        if (oldValue is not null) oldValue.IsSwitcherSelected = false;
        if (newValue is not null) newValue.IsSwitcherSelected = true;
    }

    private void SwitchSpaceAt(int index)
    {
        if (index < Spaces.Count) SwitchSpace(Spaces[index]);
    }

    /// <summary>실행 중 탭을 보관하고 있는 Space 수 (테스트·진단용).</summary>
    internal int ParkedSpaceCount => _parked.Count;

    /// <summary>
    /// 외부(탐색기·명령줄)에서 폴더 하나를 열 때: 두 창·비교 Space를 덮어쓰지 않도록 한 창 Space에서 연다.
    /// 지금이 한 창이면 그대로, 아니면 다른 한 창 Space로 전환하고, 없으면 "탐색" Space를 만든다.
    /// </summary>
    private void PrepareSpaceForSingleOpen()
    {
        if (!IsDualPane) return;
        var target = Spaces.FirstOrDefault(i => !ReferenceEquals(i, ActiveSpace) && i.Model.Layout == SpaceLayout.Single);
        if (target is null)
        {
            target = new SpaceItemViewModel(new Space
            {
                Name = L.T("탐색"),
                Layout = SpaceLayout.Single,
                Left = new PaneState { Tabs = [TabViewModel.ThisPc] },
                Compare = Compare.Options,
                Diff = _ctx.Settings.Diff,
            });
            Spaces.Add(target);
            SyncSpaceOrder();
        }

        CaptureActiveSpace();
        ApplySpace(target, parkCurrent: true);
    }

    /// <summary>
    /// 외부에서 두 폴더를 비교로 열 때: 다른 비교 Space를 덮어쓰지 않도록, 같은 쌍을 보는 비교 Space가 있으면 그리로 가고
    /// 없으면 새 비교 Space를 만든다. 전환했으면(비교가 이미 시작됨) true, 지금 Space가 바로 그 쌍이면 false.
    /// </summary>
    private bool PrepareSpaceForCompare(string left, string right)
    {
        if (IsCompareMode && SamePath(Left.ActiveTab.Path, left) && SamePath(Right.ActiveTab.Path, right)) return false;

        var target = Spaces.FirstOrDefault(i => !ReferenceEquals(i, ActiveSpace) && i.Model.Layout == SpaceLayout.Compare
                                                && SamePath(ActivePathOf(i.Model.Left), left) && SamePath(ActivePathOf(i.Model.Right), right));
        if (target is null)
        {
            target = new SpaceItemViewModel(new Space
            {
                Name = $"{DisplayNameOf(left)} ↔ {DisplayNameOf(right)}",
                Layout = SpaceLayout.Compare,
                Left = new PaneState { Tabs = [left] },
                Right = new PaneState { Tabs = [right] },
                Compare = Compare.Options,
                Diff = _ctx.Settings.Diff,
            });
            Spaces.Add(target);
            SyncSpaceOrder();
        }

        CaptureActiveSpace();
        ApplySpace(target, parkCurrent: true);
        PersistSettings();
        return true;

        static string ActivePathOf(PaneState pane)
            => pane.Tabs.Count == 0 ? TabViewModel.ThisPc : pane.Tabs[Math.Clamp(pane.ActiveTab, 0, pane.Tabs.Count - 1)];

        static string DisplayNameOf(string path)
        {
            var name = Path.GetFileName(path.TrimEnd('\\'));
            return name.Length > 0 ? name : path;
        }
    }

    private static bool SamePath(string a, string b)
        => string.Equals(TabViewModel.NormalizePath(a), TabViewModel.NormalizePath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>시작할 때: 활성 Space를 정하고 그 상태를 현재 화면 상태(최상위 설정)에 옮긴다. 창·비교 뷰모델을 만들기 전에 부른다.</summary>
    private void LoadActiveSpaceIntoSettings()
    {
        var s = _ctx.Settings;
        var active = SpaceSettings.EnsureActive(s);
        SpaceSettings.CopyToCurrent(active, s);
        _ctx.SetFilter(active.Filter);
    }

    /// <summary>Space 칩 목록을 만들고 활성 Space 칩을 돌려준다 (생성자에서 필드에 넣는다).</summary>
    private SpaceItemViewModel InitializeSpaces()
    {
        foreach (var space in _ctx.Settings.Spaces) Spaces.Add(new SpaceItemViewModel(space));
        var active = Spaces.First(i => i.Id == _ctx.Settings.ActiveSpaceId);
        active.IsActive = true;
        _spaceMru.Add(active.Id);
        _spaceBaseline = SpaceSettings.Snapshots(_ctx.Settings.Spaces);
        return active;
    }

    /// <summary>지금 화면 상태(창 구성·탭·필터·비교 조건)를 활성 Space에 기록한다.</summary>
    private void CaptureActiveSpace()
    {
        var s = _ctx.Settings;
        var space = ActiveSpace.Model;
        space.Layout = Space.LayoutOf(IsDualPane, IsCompareMode);
        space.Left = Left.SaveState();
        space.Right = Right.SaveState();
        space.Filter = s.Filter;
        space.Compare = Compare.Options;
        space.Diff = s.Diff;
        space.ShowDifferencesOnly = Compare.ShowDifferencesOnly;
        s.ActiveSpaceId = space.Id;
        ActiveSpace.Refresh();
    }

    private void ApplySpace(SpaceItemViewModel target, bool parkCurrent)
    {
        var s = _ctx.Settings;
        var space = target.Model;
        var leaving = ActiveSpace;

        _applyingSpace = true;
        try
        {
            if (IsCompareMode) Compare.Exit();

            List<TabViewModel> left, right;
            int leftActive, rightActive;
            if (_parked.Remove(space.Id, out var parked))
            {
                _parkOrder.Remove(space.Id);
                (left, leftActive, right, rightActive) = (parked.Left, parked.LeftActive, parked.Right, parked.RightActive);

                // 비교 Space는 비교가 두 탭을 다시 읽으므로 여기서 따로 읽지 않는다
                foreach (var tab in left.Concat(right)) tab.Resume(refresh: space.Layout != SpaceLayout.Compare);
            }
            else
            {
                (left, leftActive) = (Left.CreateTabs(space.Left), space.Left.ActiveTab);
                (right, rightActive) = (Right.CreateTabs(space.Right), space.Right.ActiveTab);
            }

            ActivePane = Left;
            var oldLeft = Left.ReplaceTabs(left, leftActive);
            var oldRight = Right.ReplaceTabs(right, rightActive);
            var old = new ParkedTabs(oldLeft.Tabs, oldLeft.Active, oldRight.Tabs, oldRight.Active);
            if (parkCurrent) Park(leaving.Id, old);
            else old.DisposeTabs();

            SpaceSettings.CopyToCurrent(space, s);
            Compare.Method = space.Compare.Method;
            Compare.TimeToleranceSeconds = space.Compare.TimeToleranceSeconds;
            Compare.IgnoreHourOffset = space.Compare.IgnoreHourOffset;
            Compare.CompareSubfolders = space.Compare.CompareSubfolders;
            Compare.ShowDifferencesOnly = space.ShowDifferencesOnly;
            _ctx.SetFilter(space.Filter);

            // 창 구성: 처리기는 Space 적용 중에는 비교 시작·창 읽기를 하지 않는다 (아래에서 한 번에)
            IsDualPane = space.Layout != SpaceLayout.Single;
            IsCompareMode = space.Layout == SpaceLayout.Compare;

            s.ActiveSpaceId = space.Id;
            ActiveSpace = target;
        }
        finally
        {
            _applyingSpace = false;
        }

        // 새로 만든 탭은 활성화될 때 스스로 읽는다. 비교 Space는 여기서 비교를 시작한다
        if (IsCompareMode) Compare.Enter(Left.ActiveTab, Right.ActiveTab);

        OnPropertyChanged(nameof(ActiveTab));
        OnPaneStateChanged(ActivePane);
        Commands.RaiseCanExecuteChanged();
        UpdateStatus();
        FocusPaneRequested?.Invoke(this, ActivePane);
    }

    /// <summary>새 Space를 넣고 바로 전환한다. 호출자가 파일 비교 닫기 확인을 먼저 끝낸다.</summary>
    /// <param name="captured">호출자가 방금 활성 Space를 기록했으면 true (다시 기록하지 않는다).</param>
    private void AddAndSwitch(Space space, SpaceItemViewModel? after = null, bool captured = false)
    {
        if (!captured) CaptureActiveSpace();
        var item = new SpaceItemViewModel(space);
        Spaces.Insert(Spaces.IndexOf(after ?? ActiveSpace) + 1, item);
        SyncSpaceOrder();
        ApplySpace(item, parkCurrent: true);
        PersistSettings();
    }

    /// <summary>떠나는 Space의 탭을 보관한다: 감시를 멈추고, 보관 수가 넘치면 가장 오래된 것부터 해제한다.</summary>
    private void Park(string id, ParkedTabs tabs)
    {
        DropParked(id);
        foreach (var tab in tabs.Left.Concat(tabs.Right)) tab.Suspend();
        _parked[id] = tabs;
        _parkOrder.Add(id);
        while (_parkOrder.Count > MaxParkedSpaces) DropParked(_parkOrder[0]);
    }

    /// <summary>
    /// 저장 직전: 다른 창이 같은 설정 파일에 남긴 Space 변경(추가·삭제·수정)을 이 창 목록에 합친다.
    /// 그대로 저장하면 먼저 떠 있던 창의 옛 목록이 다른 창에서 만든 Space를 지우기 때문이다.
    /// </summary>
    private void MergeSpacesFromDisk()
    {
        AppSettings disk;
        try
        {
            disk = _store.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        SpaceSettings.Normalize(disk);
        var merge = SpaceSettings.Merge(Spaces.Select(i => i.Model).ToList(), _spaceBaseline, disk.Spaces, ActiveSpace.Id);
        foreach (var (mine, theirs) in merge.Updated)
        {
            mine.CopyFrom(theirs);
            DropParked(mine.Id); // 보관한 탭은 옛 내용이라 버리고, 돌아오면 새 내용으로 만든다
            Spaces.FirstOrDefault(i => i.Id == mine.Id)?.Refresh();
        }

        foreach (var removed in merge.Removed)
        {
            DropParked(removed.Id);
            if (Spaces.FirstOrDefault(i => i.Id == removed.Id) is { } item) Spaces.Remove(item);
        }

        foreach (var added in merge.Added) Spaces.Add(new SpaceItemViewModel(added));
        if (merge.HasChanges) SyncSpaceOrder();
        _spaceBaseline = SpaceSettings.Snapshots(Spaces.Select(i => i.Model));
    }

    private void DropParked(string id)
    {
        _parkOrder.Remove(id);
        if (_parked.Remove(id, out var parked)) parked.DisposeTabs();
    }

    private void SyncSpaceOrder()
    {
        _ctx.Settings.Spaces = Spaces.Select(i => i.Model).ToList();
        Commands.RaiseCanExecuteChanged();
    }

    /// <summary>Space 변경은 바로 파일에 남긴다 (실행 중 비정상 종료로 Space를 잃지 않게).</summary>
    private void PersistSettings()
    {
        SaveState();
        try
        {
            _store.Save(_ctx.Settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowNotice(L.T("설정을 저장하지 못했습니다: ") + ex.Message);
        }
    }

    partial void OnActiveSpaceChanged(SpaceItemViewModel? oldValue, SpaceItemViewModel newValue)
    {
        if (oldValue is not null) oldValue.IsActive = false;
        newValue.IsActive = true;
        _spaceMru.Remove(newValue.Id);
        _spaceMru.Insert(0, newValue.Id);
    }

    /// <summary>떠난 Space의 탭 (실행 중에만 보관).</summary>
    private sealed record ParkedTabs(List<TabViewModel> Left, int LeftActive, List<TabViewModel> Right, int RightActive)
    {
        public void DisposeTabs()
        {
            foreach (var tab in Left.Concat(Right)) tab.Dispose();
        }
    }
}
