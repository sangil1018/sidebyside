using System.ComponentModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using SideBySide.App.Infrastructure;
using SideBySide.App.Services;
using SideBySide.Core.Compare;
using SideBySide.Core.Localization;

namespace SideBySide.App.Dialogs;

/// <summary>
/// 비교 복사에서 반대쪽이 더 최신이거나 수정 시각이 같아 건너뛸 파일이 있을 때, 덮어쓸 파일을 골라 강제 복사한다.
/// 처음에는 아무것도 고르지 않고, 기본 버튼(Enter)은 안전한 쪽(건너뛰기, 복사할 다른 파일이 없으면 작업 취소)이다.
/// </summary>
public partial class ForceCopyDialog : Window
{
    private readonly List<Row> _rows;

    public ForceCopyDialog(CompareCopyPlan plan, string destination, bool toRight)
    {
        InitializeComponent();
        var sourceSide = toRight ? L.T("왼쪽") : L.T("오른쪽");
        var targetSide = toRight ? L.T("오른쪽") : L.T("왼쪽");

        Headline.Text = L.F("{0} 창 파일이 더 최신이거나 수정 시각이 같은 {1}개를 건너뜁니다.", targetSide, plan.NotNewer);
        Subline.Text = plan.IsEmpty
            ? L.T("덮어쓸 파일만 체크하세요. 그 밖에 복사할 파일은 없습니다.")
            : L.T("덮어쓸 파일만 체크하세요. 체크하지 않은 파일은 건너뛰고, 나머지 다른 파일은 그대로 복사합니다.");
        SourceHeader.Text = L.F("{0} (복사할 쪽)", sourceSide);
        TargetHeader.Text = L.F("{0} (덮어쓸 쪽)", targetSide);

        _rows = plan.NotNewerFiles.Select(f => Row.From(f, destination)).ToList();
        foreach (var row in _rows) row.PropertyChanged += OnRowChanged;
        FileList.ItemsSource = _rows;

        var warnings = new List<string>();
        if (plan.NotNewerReadOnly > 0) warnings.Add(L.F("읽기 전용 {0}개 포함", plan.NotNewerReadOnly));
        if (plan.NotNewerLinks > 0) warnings.Add(L.F("링크(심볼릭 링크·정션) {0}개는 제외", plan.NotNewerLinks));
        WarningText.Text = string.Join(" · ", warnings);
        WarningLine.Visibility = warnings.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (plan.IsEmpty)
        {
            // 건너뛰면 할 일이 없으므로 '건너뛰기' 대신 작업 취소가 기본
            SkipButton.Visibility = Visibility.Collapsed;
            SkipButton.IsDefault = false;
            CancelButton.IsDefault = true;
        }

        // 행 목록에 스크롤 막대가 생기면 머리글도 그만큼 오른쪽을 비워 열을 맞춘다
        RowsScroll.ScrollChanged += (_, _) =>
            HeaderGrid.Margin = new Thickness(0, 0, Math.Max(0, RowsScroll.ActualWidth - RowsScroll.ViewportWidth), 0);

        UpdateSelection();
        Loaded += (_, _) => (plan.IsEmpty ? CancelButton : SkipButton).Focus();
    }

    /// <summary>대화상자의 답 (닫기 전까지는 취소).</summary>
    public ForceCopyDecision Decision { get; private set; } = ForceCopyDecision.Cancel;

    private int SelectedCount => _rows.Count(r => r.IsSelected);

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Row.IsSelected)) UpdateSelection();
    }

    private void UpdateSelection()
    {
        var count = SelectedCount;
        ForceButton.Content = L.F("선택한 {0}개 덮어쓰기", count);
        ForceButton.IsEnabled = count > 0;
        SelectAllBox.IsChecked = count == _rows.Count && count > 0;
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        var select = SelectAllBox.IsChecked == true;
        foreach (var row in _rows) row.IsSelected = select;
    }

    private void Finish(ForceCopyDecision decision)
    {
        Decision = decision;
        DialogResult = true;
    }

    private void OnForce(object sender, RoutedEventArgs e)
    {
        var selected = _rows.Where(r => r.IsSelected).Select(r => r.File).ToList();
        if (selected.Count > 0) Finish(new ForceCopyDecision(ForceCopyChoice.Force, selected));
    }

    private void OnSkip(object sender, RoutedEventArgs e) => Finish(ForceCopyDecision.Skip);

    private void OnCancel(object sender, RoutedEventArgs e) => Finish(ForceCopyDecision.Cancel);

    /// <summary>목록 한 줄: 파일 이름(굵게)과 폴더(흐리게), 양쪽 크기·수정 시각, 덮어쓸 쪽이 더 최신인지·읽기 전용인지.</summary>
    public sealed partial class Row : ObservableObject
    {
        [ObservableProperty]
        private bool _isSelected;

        private Row(CompareCopyFile file, string name, string folder, string sourceText, string targetText, bool targetNewer)
        {
            File = file;
            Name = name;
            Folder = folder;
            SourceText = sourceText;
            TargetText = targetText;
            TargetNewer = targetNewer;
        }

        public CompareCopyFile File { get; }

        public string Name { get; }

        public string Folder { get; }

        public string Target => File.Target;

        public string SourceText { get; }

        public string TargetText { get; }

        public bool TargetNewer { get; }

        public bool TargetReadOnly => File.TargetReadOnly;

        public static Row From(CompareCopyFile file, string destination)
        {
            var relative = Path.GetRelativePath(destination, file.Target);
            var folder = Path.GetDirectoryName(relative) ?? string.Empty;

            string source;
            DateTime? sourceModified = null;
            try
            {
                var info = new FileInfo(file.Source);
                sourceModified = info.LastWriteTimeUtc;
                source = Describe(info.Length, info.LastWriteTimeUtc);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                source = "?";
            }

            var target = file.ExpectedTargetSize is { } size && file.ExpectedTargetModifiedUtc is { } modified
                ? Describe(size, modified)
                : "?";
            var newer = file.ExpectedTargetModifiedUtc is { } t && sourceModified is { } s && t > s;
            return new Row(file, Path.GetFileName(relative), folder, source, target, newer);
        }

        private static string Describe(long size, DateTime modifiedUtc) => Formatting.Size(size) + " · " + Formatting.Date(modifiedUtc);
    }
}
