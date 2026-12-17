using System.Runtime.InteropServices;
using System.Security.Principal;
using SideBySide.Core.RecycleBin;

namespace SideBySide.Modules.SystemCleaner;

/// <summary>현재 사용자의 휴지통 (모든 로컬 드라이브의 <c>$Recycle.Bin\&lt;SID&gt;</c>).</summary>
public static class RecycleBin
{
    /// <summary>모든 드라이브의 휴지통 항목 (최근에 지운 것부터).</summary>
    public static List<RecycledItem> ListAll(CancellationToken token = default)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        var items = new List<RecycledItem>();
        if (sid is null) return items;

        foreach (var drive in DriveInfo.GetDrives())
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable) || !drive.IsReady) continue;
                items.AddRange(RecycleBinStore.List(Path.Combine(drive.RootDirectory.FullName, "$Recycle.Bin", sid)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return items.OrderByDescending(i => i.DeletedUtc).ToList();
    }

    /// <summary>휴지통을 비운다 (확인·진행 창·소리 없이). 성공하면 true.</summary>
    public static bool Empty()
    {
        var hr = SHEmptyRecycleBin(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
        return hr == 0 || hr == unchecked((int)0x8000FFFF); // E_UNEXPECTED = 이미 비어 있음
    }

    private const uint SHERB_NOCONFIRMATION = 0x1;
    private const uint SHERB_NOPROGRESSUI = 0x2;
    private const uint SHERB_NOSOUND = 0x4;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
