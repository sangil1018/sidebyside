using SideBySide.Core.Localization;

namespace SideBySide.App.Infrastructure;

/// <summary>
/// 두 창을 화면 위치로 부르는 이름. 가로 모드는 왼쪽·오른쪽, 세로 모드는 위·아래 (왼쪽 창이 위, 오른쪽 창이 아래).
/// 배치는 앱 전체에 하나라 MainViewModel이 바뀔 때마다 <see cref="IsVertical"/>을 맞춰 둔다.
/// </summary>
public static class PaneNames
{
    public static bool IsVertical { get; set; }

    /// <summary>"왼쪽"/"오른쪽" 또는 "위"/"아래".</summary>
    public static string Side(bool right) => IsVertical
        ? right ? L.T("아래") : L.T("위")
        : right ? L.T("오른쪽") : L.T("왼쪽");

    /// <summary>"왼쪽 창"/"오른쪽 창" 또는 "위 창"/"아래 창".</summary>
    public static string Pane(bool right) => IsVertical
        ? right ? L.T("아래 창") : L.T("위 창")
        : right ? L.T("오른쪽 창") : L.T("왼쪽 창");
}
