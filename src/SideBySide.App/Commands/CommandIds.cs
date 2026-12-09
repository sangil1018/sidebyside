namespace SideBySide.App.Commands;

/// <summary>앱의 모든 명령 ID. 새 명령은 여기와 <see cref="CommandRegistry"/>에 한 줄씩 추가하고 MainViewModel에서 동작을 등록한다.</summary>
public static class CommandIds
{
    // 모드·레이아웃
    public const string ToggleDualPane = nameof(ToggleDualPane);
    public const string ToggleSplitOrientation = nameof(ToggleSplitOrientation);
    public const string ToggleCompare = nameof(ToggleCompare);
    public const string TogglePreview = nameof(TogglePreview);
    public const string ToggleSidebar = nameof(ToggleSidebar);
    public const string ToggleHidden = nameof(ToggleHidden);
    public const string ToggleTheme = nameof(ToggleTheme);
    public const string OpenSettings = nameof(OpenSettings);
    public const string SwitchPane = nameof(SwitchPane);
    public const string SwapPanes = nameof(SwapPanes);
    public const string ViewDetails = nameof(ViewDetails);
    public const string ViewMediumIcons = nameof(ViewMediumIcons);
    public const string ViewLargeIcons = nameof(ViewLargeIcons);

    // 탭
    public const string NewTab = nameof(NewTab);
    public const string CloseTab = nameof(CloseTab);
    public const string NextTab = nameof(NextTab);
    public const string PrevTab = nameof(PrevTab);

    // 탐색
    public const string Back = nameof(Back);
    public const string Forward = nameof(Forward);
    public const string Up = nameof(Up);
    public const string Refresh = nameof(Refresh);
    public const string FocusAddress = nameof(FocusAddress);
    public const string FocusSearch = nameof(FocusSearch);
    public const string SearchSubfolders = nameof(SearchSubfolders);
    public const string Cancel = nameof(Cancel);

    // 파일 작업
    public const string Open = nameof(Open);
    public const string Undo = nameof(Undo);
    public const string Rename = nameof(Rename);
    public const string Delete = nameof(Delete);
    public const string DeletePermanent = nameof(DeletePermanent);
    public const string Copy = nameof(Copy);
    public const string Cut = nameof(Cut);
    public const string Paste = nameof(Paste);
    public const string NewFolder = nameof(NewFolder);
    public const string NewTextFile = nameof(NewTextFile);
    public const string Properties = nameof(Properties);
    public const string CopyPath = nameof(CopyPath);
    public const string ShowContextMenu = nameof(ShowContextMenu);
    public const string OpenTerminal = nameof(OpenTerminal);
    public const string PinFavorite = nameof(PinFavorite);
    public const string CopyToRight = nameof(CopyToRight);
    public const string CopyToLeft = nameof(CopyToLeft);
    public const string MoveToRight = nameof(MoveToRight);
    public const string MoveToLeft = nameof(MoveToLeft);
    public const string EjectDrive = nameof(EjectDrive);

    // 필터
    public const string EditFilter = nameof(EditFilter);
    public const string ClearFilter = nameof(ClearFilter);

    // 비교
    public const string NextDifference = nameof(NextDifference);
    public const string PrevDifference = nameof(PrevDifference);
    public const string ToggleDifferencesOnly = nameof(ToggleDifferencesOnly);
    public const string CompareSelectedFiles = nameof(CompareSelectedFiles);

    // Space
    public const string NewSpace = nameof(NewSpace);
    public const string NextSpace = nameof(NextSpace);
    public const string PrevSpace = nameof(PrevSpace);
    public const string RenameSpace = nameof(RenameSpace);
    public const string DuplicateSpace = nameof(DuplicateSpace);
    public const string DeleteSpace = nameof(DeleteSpace);

    /// <summary>번호로 바로 가는 Space 명령 수 (Ctrl+Alt+1..9).</summary>
    public const int SpaceSlots = 9;

    /// <summary>n번째(1부터) Space로 전환하는 명령 ID.</summary>
    public static string SwitchSpace(int n) => "SwitchSpace" + n;

    /// <summary>
    /// 번호 전환 명령 묶음의 대표 (환경설정에는 이 한 줄만 "Space 1~9로 전환"으로 보이고,
    /// 여기에 정한 수정 키가 1~9 모두에 적용된다).
    /// </summary>
    public static string SwitchSpaceGroup => SwitchSpace(1);

    public static bool IsSwitchSpace(string id)
        => id.StartsWith("SwitchSpace", StringComparison.Ordinal) && int.TryParse(id.AsSpan("SwitchSpace".Length), out var n) && n is >= 1 and <= SpaceSlots;

    // 파일 비교 화면
    public const string DiffNext = nameof(DiffNext);
    public const string DiffPrev = nameof(DiffPrev);
    public const string DiffApplyToRight = nameof(DiffApplyToRight);
    public const string DiffApplyToLeft = nameof(DiffApplyToLeft);
    public const string DiffSave = nameof(DiffSave);
    public const string DiffUndo = nameof(DiffUndo);
    public const string DiffToggleEdit = nameof(DiffToggleEdit);
    public const string DiffClose = nameof(DiffClose);
}
