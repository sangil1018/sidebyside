using CommunityToolkit.Mvvm.ComponentModel;
using SideBySide.App.Infrastructure;
using SideBySide.Core.Localization;
using SideBySide.Core.Settings;
using SideBySide.Core.Spaces;

namespace SideBySide.App.ViewModels;

/// <summary>제목 표시줄 Space 칩 하나.</summary>
public sealed partial class SpaceItemViewModel(Space model) : ObservableObject
{
    /// <summary>아이콘 고르기에 보여 줄 Segoe 글리프.</summary>
    public static IReadOnlyList<string> IconChoices { get; } =
    [
        "", "", "", "", "", "",
        "", "", "", "", "", "",
    ];

    [ObservableProperty]
    private bool _isActive;

    /// <summary>Space 전환 목록(Alt+S)에서 지금 고른 항목인지.</summary>
    [ObservableProperty]
    private bool _isSwitcherSelected;

    public Space Model { get; } = model;

    public string Id => Model.Id;

    public string Name => Model.Name;

    public string Glyph => Model.Icon.Length > 0 ? Model.Icon : DefaultGlyph(Model.Layout);

    public string ToolTip
    {
        get
        {
            var layout = Model.Layout switch
            {
                SpaceLayout.Dual => L.T("두 창"),
                SpaceLayout.Compare => L.T("두 창 비교"),
                _ => L.T("한 창"),
            };
            var lines = new List<string> { $"{Model.Name} · {layout}", PaneNames.Side(right: false) + ": " + Describe(Model.Left) };
            if (Model.Layout != SpaceLayout.Single) lines.Add(PaneNames.Side(right: true) + ": " + Describe(Model.Right));
            return string.Join("\n", lines);
        }
    }

    public static string DefaultGlyph(SpaceLayout layout) => layout switch
    {
        SpaceLayout.Dual => "",
        SpaceLayout.Compare => "",
        _ => "",
    };

    /// <summary>이름·아이콘·구성이 바뀌었을 때 칩 표시를 다시 읽게 한다.</summary>
    public void Refresh()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Glyph));
        OnPropertyChanged(nameof(ToolTip));
    }

    private static string Describe(PaneState pane)
    {
        if (pane.Tabs.Count == 0) return L.T("내 PC");
        var active = pane.Tabs[Math.Clamp(pane.ActiveTab, 0, pane.Tabs.Count - 1)];
        var text = string.IsNullOrEmpty(active) ? L.T("내 PC") : active;
        return pane.Tabs.Count > 1 ? L.F("{0} (탭 {1}개)", text, pane.Tabs.Count) : text;
    }
}
