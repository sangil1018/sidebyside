using SideBySide.Core.Compare;
using SideBySide.Core.FileSystem;
using SideBySide.Core.Filtering;
using SideBySide.Core.Rename;

namespace SideBySide.App.Services;

/// <summary>비교 복사에서 건너뛸 파일(반대쪽이 더 최신이거나 시각이 같음)을 어떻게 할지.</summary>
public enum ForceCopyChoice
{
    /// <summary>고른 파일(<see cref="ForceCopyDecision.Selected"/>)을 강제로 덮어쓰고, 나머지는 건너뛴다.</summary>
    Force,

    /// <summary>건너뛰고 나머지만 복사한다.</summary>
    Skip,

    /// <summary>아무것도 복사하지 않는다.</summary>
    Cancel,
}

/// <summary>강제 복사 질문의 답: 선택과, <see cref="ForceCopyChoice.Force"/>일 때 덮어쓸 파일.</summary>
public sealed record ForceCopyDecision(ForceCopyChoice Choice, IReadOnlyList<CompareCopyFile> Selected)
{
    public static ForceCopyDecision Skip { get; } = new(ForceCopyChoice.Skip, []);

    public static ForceCopyDecision Cancel { get; } = new(ForceCopyChoice.Cancel, []);
}

/// <summary>뷰모델이 창을 직접 만들지 않도록 대화상자를 추상화.</summary>
public interface IDialogService
{
    void ShowError(string message);

    bool Confirm(string message, string title);

    /// <summary>예=true, 아니요=false, 취소=null.</summary>
    bool? AskYesNoCancel(string message, string title);

    string? Prompt(string title, string label, string initialValue);

    /// <summary>복사/이동 중 같은 이름 충돌. (선택, 나머지 모두에 적용 여부)</summary>
    (ConflictChoice Choice, bool ApplyToAll) ResolveConflict(TransferConflict conflict);

    /// <summary>
    /// 비교 복사의 강제 복사 여부. 건너뛸 파일 목록에서 덮어쓸 파일을 고르게 하고, 기본 선택은 안전한 쪽(건너뛰기 또는 취소)이다.
    /// <paramref name="toRight"/>는 왼쪽 → 오른쪽 복사인지 (창 이름으로 안내하기 위해).
    /// </summary>
    ForceCopyDecision AskForceCopy(CompareCopyPlan plan, string destination, bool toRight);

    /// <summary>필터 편집. 프리셋 목록은 대화상자 안에서 수정될 수 있다.</summary>
    FilterSettings? EditFilter(FilterSettings current, IList<FilterSettings> presets);

    /// <summary>다중 이름 바꾸기. 적용한 항목 목록(실행 취소용), 취소했으면 null.</summary>
    IReadOnlyList<RenamePreview>? BatchRename(IReadOnlyList<string> paths);

    /// <summary>환경설정. 확인하면 새 값, 취소하면 null.</summary>
    AppPreferences? EditPreferences(AppPreferences current);
}
