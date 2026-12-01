using System.Collections.ObjectModel;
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
/// </summary>
public sealed partial class MainViewModel
{
    private readonly Dictionary<string, ParkedTabs> _parked = [];
    private bool _applyingSpace;

    /// <summary>이 창이 마지막으로 설정 파일과 맞춘 Space 내용 (Id → JSON). 여러 창 병합의 기준점.</summary>
    private Dictionary<string, string> _spaceBaseline = [];

    [ObservableProperty]
    private SpaceItemViewModel _activeSpace = null!;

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

        CaptureActiveSpace();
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
        if (ReferenceEquals(item, ActiveSpace)) CaptureActiveSpace();
        AddAndSwitch(item.Model.Clone(L.F("{0} 복사본", item.Name)), after: item);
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

    public void MoveSpace(SpaceItemViewModel item, int delta)
    {
        var from = Spaces.IndexOf(item);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= Spaces.Count) return;
        Spaces.Move(from, to);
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

    private void CycleSpace(int delta)
    {
        if (Spaces.Count < 2) return;
        var index = (Spaces.IndexOf(ActiveSpace) + delta + Spaces.Count) % Spaces.Count;
        SwitchSpace(Spaces[index]);
    }

    private void SwitchSpaceAt(int index)
    {
        if (index < Spaces.Count) SwitchSpace(Spaces[index]);
    }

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
                (left, leftActive, right, rightActive) = (parked.Left, parked.LeftActive, parked.Right, parked.RightActive);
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
            if (parkCurrent) _parked[leaving.Id] = old;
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

    private void AddAndSwitch(Space space, SpaceItemViewModel? after = null)
    {
        var item = new SpaceItemViewModel(space);
        Spaces.Insert(Spaces.IndexOf(after ?? ActiveSpace) + 1, item);
        SyncSpaceOrder();
        if (!CloseDiffForModeChange())
        {
            PersistSettings();
            return;
        }

        CaptureActiveSpace();
        ApplySpace(item, parkCurrent: true);
        PersistSettings();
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
