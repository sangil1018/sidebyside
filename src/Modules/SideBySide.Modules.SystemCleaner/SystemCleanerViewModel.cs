using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SideBySide.Core.FileSystem;
using SideBySide.Core.Localization;
using SideBySide.Core.RecycleBin;

namespace SideBySide.Modules.SystemCleaner;

public enum CleanerPage
{
    RecycleBin,
    Programs,
}

/// <summary>휴지통 항목 한 줄.</summary>
public sealed class RecycledRow(RecycledItem item)
{
    public RecycledItem Item { get; } = item;

    public string Name => Path.GetFileName(Item.OriginalPath) is { Length: > 0 } n ? n : Item.OriginalPath;

    public string Folder => Path.GetDirectoryName(Item.OriginalPath) ?? string.Empty;

    public DateTime Deleted => Item.DeletedUtc.ToLocalTime();

    public long Size => Item.Size;

    public string SizeText => SystemCleanerViewModel.FormatBytes(Item.Size);
}

/// <summary>설치된 프로그램 한 줄.</summary>
public sealed class ProgramRow(InstalledProgram program)
{
    public InstalledProgram Program { get; } = program;

    public string Name => Program.Name;

    public string Publisher => Program.Publisher ?? string.Empty;

    public string Version => Program.Version ?? string.Empty;

    public long Size => Program.SizeBytes ?? 0;

    public string SizeText => Program.SizeBytes is { } b ? SystemCleanerViewModel.FormatBytes(b) : string.Empty;

    public string InstalledText => Program.InstallDate?.ToString("d") ?? string.Empty;

    public string ScopeText => Program.IsPerUser ? L.T("현재 사용자") : L.T("모든 사용자");
}

/// <summary>제거 뒤 남은 흔적 하나 (폴더 또는 레지스트리 항목).</summary>
public sealed partial class LeftoverRow : ObservableObject
{
    [ObservableProperty]
    private bool _isChecked = true;

    public required string Display { get; init; }

    public required string Kind { get; init; }

    public string? Folder { get; init; }

    public InstalledProgram? Key { get; init; }
}

/// <summary>
/// 클리너: 휴지통(보기·복원·영구 삭제·비우기)과 프로그램 제거(제거 프로그램 실행 → 남은 폴더·레지스트리 정리).
/// </summary>
public sealed partial class SystemCleanerViewModel : ObservableObject
{
    private readonly IModuleHost _host;
    private readonly LeftoverPolicy _policy;
    private CancellationTokenSource? _cts;
    private bool _programsLoaded;

    public SystemCleanerViewModel(IModuleHost host, LeftoverPolicy? policy = null)
    {
        _host = host;
        _policy = policy ?? LeftoverPolicy.Default;
        ProgramsView = CollectionViewSource.GetDefaultView(Programs);
        ProgramsView.Filter = o => o is ProgramRow row && MatchesSearch(row);
    }

    public ObservableCollection<RecycledRow> RecycledItems { get; } = [];

    public ObservableCollection<ProgramRow> Programs { get; } = [];

    public ICollectionView ProgramsView { get; }

    public ObservableCollection<LeftoverRow> Leftovers { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecycleBinPage), nameof(IsProgramsPage))]
    private CleanerPage _page;

    public bool IsRecycleBinPage
    {
        get => Page == CleanerPage.RecycleBin;
        set
        {
            if (value) Page = CleanerPage.RecycleBin;
        }
    }

    public bool IsProgramsPage
    {
        get => Page == CleanerPage.Programs;
        set
        {
            if (value) Page = CleanerPage.Programs;
        }
    }

    [ObservableProperty]
    private string _recycleSummary = string.Empty;

    [ObservableProperty]
    private string _programSummary = string.Empty;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UninstallCommand), nameof(ForceRemoveCommand), nameof(OpenInstallFolderCommand))]
    private ProgramRow? _selectedProgram;

    /// <summary>남은 흔적을 보여 주는 프로그램 (없으면 흔적 목록을 숨긴다).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLeftovers))]
    private InstalledProgram? _leftoverProgram;

    [ObservableProperty]
    private string _leftoverNote = string.Empty;

    public bool HasLeftovers => LeftoverProgram is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(EmptyRecycleBinCommand), nameof(UninstallCommand), nameof(ForceRemoveCommand), nameof(RemoveLeftoversCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private double _progress = double.NaN;

    [ObservableProperty]
    private string _status = string.Empty;

    partial void OnPageChanged(CleanerPage value)
    {
        Status = string.Empty;
        if (value == CleanerPage.Programs && !_programsLoaded && !IsBusy) _ = LoadProgramsAsync();
    }

    partial void OnSearchTextChanged(string value) => ProgramsView.Refresh();

    private bool MatchesSearch(ProgramRow row)
    {
        var q = SearchText.Trim();
        return q.Length == 0
               || row.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase)
               || row.Publisher.Contains(q, StringComparison.CurrentCultureIgnoreCase);
    }

    private bool NotBusy() => !IsBusy;

    // ── 공통 ────────────────────────────────────────────────────────

    /// <summary>모듈을 열 때: 고른 쪽 화면으로 가서 처음이면 읽는다.</summary>
    public async Task OpenAsync(CleanerPage page)
    {
        Page = page;
        if (IsBusy) return;
        if (page == CleanerPage.RecycleBin) await LoadRecycleBinAsync();
        else if (!_programsLoaded) await LoadProgramsAsync();
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private Task RefreshAsync() => Page == CleanerPage.RecycleBin ? LoadRecycleBinAsync() : LoadProgramsAsync();

    [RelayCommand]
    private void CancelWork() => Cancel();

    public void Cancel() => _cts?.Cancel();

    private CancellationToken Begin(string status)
    {
        IsBusy = true;
        Progress = double.NaN;
        Status = status;
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    private void Finish()
    {
        IsBusy = false;
        Progress = double.NaN;
        _cts?.Dispose();
        _cts = null;
    }

    // ── 휴지통 ──────────────────────────────────────────────────────

    public async Task LoadRecycleBinAsync()
    {
        var token = Begin(L.T("휴지통을 읽는 중…"));
        try
        {
            var items = await Task.Run(() => RecycleBin.ListAll(token), token);
            RecycledItems.Clear();
            foreach (var item in items) RecycledItems.Add(new RecycledRow(item));
            UpdateRecycleSummary();
            Status = string.Empty;
        }
        catch (OperationCanceledException)
        {
            Status = L.T("취소했습니다.");
        }
        finally
        {
            Finish();
        }
    }

    private void UpdateRecycleSummary()
        => RecycleSummary = RecycledItems.Count == 0
            ? L.T("휴지통이 비어 있습니다.")
            : L.F("{0:N0}개 · {1}", RecycledItems.Count, FormatBytes(RecycledItems.Sum(i => i.Size)));

    public async Task RestoreAsync(IReadOnlyList<RecycledRow> rows)
    {
        if (rows.Count == 0 || IsBusy)
        {
            if (rows.Count == 0) Status = L.T("복원할 항목을 고르세요.");
            return;
        }

        Begin(L.T("복원 중…"));
        IReadOnlyList<string> restored;
        try
        {
            restored = await Task.Run(() => RecycleBinStore.RestoreItems(rows.Select(r => r.Item).ToList()));
        }
        finally
        {
            Finish();
        }

        foreach (var folder in restored.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            _host.RefreshFolder(folder);
        await LoadRecycleBinAsync();
        var skipped = rows.Count - restored.Count;
        Status = skipped == 0
            ? L.F("{0:N0}개를 원래 위치로 복원했습니다.", restored.Count)
            : L.F("{0:N0}개 복원, {1:N0}개는 원래 위치에 같은 이름이 있거나 옮길 수 없어 건너뛰었습니다.", restored.Count, skipped);
    }

    public async Task DeletePermanentlyAsync(IReadOnlyList<RecycledRow> rows)
    {
        if (rows.Count == 0 || IsBusy)
        {
            if (rows.Count == 0) Status = L.T("삭제할 항목을 고르세요.");
            return;
        }

        if (!_host.Confirm(L.F("휴지통에서 {0:N0}개 항목을 영구 삭제합니다. 되돌릴 수 없습니다.", rows.Count), L.T("클리너"))) return;

        Begin(L.T("삭제 중…"));
        int deleted;
        try
        {
            deleted = await Task.Run(() => RecycleBinStore.DeleteItems(rows.Select(r => r.Item).ToList()));
        }
        finally
        {
            Finish();
        }

        await LoadRecycleBinAsync();
        Status = deleted == rows.Count
            ? L.F("{0:N0}개를 영구 삭제했습니다.", deleted)
            : L.F("{0:N0}개 삭제, {1:N0}개는 사용 중이거나 권한이 없어 남았습니다.", deleted, rows.Count - deleted);
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task EmptyRecycleBinAsync()
    {
        if (RecycledItems.Count == 0)
        {
            Status = L.T("휴지통이 비어 있습니다.");
            return;
        }

        if (!_host.Confirm(L.F("휴지통의 {0:N0}개 항목({1})을 모두 영구 삭제합니다. 되돌릴 수 없습니다.", RecycledItems.Count, FormatBytes(RecycledItems.Sum(i => i.Size))),
                L.T("휴지통 비우기"))) return;

        Begin(L.T("휴지통을 비우는 중…"));
        bool ok;
        try
        {
            ok = await Task.Run(RecycleBin.Empty);
        }
        finally
        {
            Finish();
        }

        await LoadRecycleBinAsync();
        Status = ok ? L.T("휴지통을 비웠습니다.") : L.T("휴지통을 다 비우지 못했습니다 (사용 중인 항목이 있을 수 있습니다).");
    }

    [RelayCommand]
    private void OpenWindowsRecycleBin()
    {
        try
        {
            Process.Start(new ProcessStartInfo("shell:RecycleBinFolder") { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _host.ShowError(ex.Message);
        }
    }

    // ── 프로그램 제거 ───────────────────────────────────────────────

    public async Task LoadProgramsAsync()
    {
        var token = Begin(L.T("설치된 프로그램을 읽는 중…"));
        try
        {
            var selectedId = SelectedProgram?.Program.Id;
            var programs = await Task.Run(ProgramRegistry.ReadAll, token);
            Programs.Clear();
            foreach (var p in programs) Programs.Add(new ProgramRow(p));
            SelectedProgram = Programs.FirstOrDefault(p => p.Program.Id == selectedId);
            ProgramSummary = L.F("프로그램 {0:N0}개 · {1}", Programs.Count, FormatBytes(Programs.Sum(p => p.Size)));
            _programsLoaded = true;
            Status = string.Empty;
        }
        catch (OperationCanceledException)
        {
            Status = L.T("취소했습니다.");
        }
        finally
        {
            Finish();
        }
    }

    private bool CanActOnProgram() => !IsBusy && SelectedProgram is not null;

    /// <summary>제거 프로그램을 실행하고, 끝나면 남은 폴더·레지스트리 항목을 찾는다.</summary>
    [RelayCommand(CanExecute = nameof(CanActOnProgram))]
    private async Task UninstallAsync()
    {
        if (SelectedProgram?.Program is not { } program) return;
        if (SystemCleaner.UninstallCommand.For(program) is not { } command)
        {
            _host.ShowError(L.F("'{0}'에는 등록된 제거 프로그램이 없습니다. '강제 제거'로 남은 항목을 지울 수 있습니다.", program.Name));
            return;
        }

        if (!_host.Confirm(L.F("'{0}'을(를) 제거합니다. 프로그램의 제거 마법사가 실행됩니다.\n\n끝나면 남은 폴더와 레지스트리 항목을 찾아 보여 줍니다.", program.Name), L.T("프로그램 제거")))
            return;

        ClearLeftovers();
        var token = Begin(L.F("'{0}' 제거 프로그램 실행 중… 제거 마법사를 마치세요.", program.Name));
        try
        {
            using (var process = Process.Start(new ProcessStartInfo(command.FileName, command.Arguments) { UseShellExecute = true }))
            {
                if (process is not null) await process.WaitForExitAsync(token);
            }

            // 일부 제거 프로그램은 임시 폴더에 자신을 복사해 실행하고 바로 끝난다: 항목이 사라질 때까지 잠시 더 본다
            Status = L.T("제거가 끝나기를 기다리는 중…");
            var watch = Stopwatch.StartNew();
            while (ProgramRegistry.Exists(program.Scope, program.KeyName) && watch.Elapsed < TimeSpan.FromMinutes(3))
                await Task.Delay(1500, token);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Finish();
            Status = L.T("관리자 권한을 거부해 제거하지 않았습니다."); // 1223 = 사용자가 UAC를 거부
            return;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            Finish();
            Status = string.Empty;
            _host.ShowError(L.F("제거 프로그램을 실행하지 못했습니다.\n{0}\n\n'강제 제거'로 남은 항목을 지울 수 있습니다.", ex.Message));
            return;
        }
        catch (OperationCanceledException)
        {
            Finish();
            Status = L.T("기다리기를 멈췄습니다. 제거를 마친 뒤 '강제 제거'로 남은 항목을 찾을 수 있습니다.");
            return;
        }

        Finish();
        await ScanLeftoversAsync(program, afterUninstall: true);
        await LoadProgramsAsync();
    }

    /// <summary>제거 프로그램을 실행하지 않고 등록 항목과 설치 폴더를 지운다 (제거 프로그램이 없거나 고장 난 경우).</summary>
    [RelayCommand(CanExecute = nameof(CanActOnProgram))]
    private Task ForceRemoveAsync()
        => SelectedProgram?.Program is { } program ? ScanLeftoversAsync(program, afterUninstall: false) : Task.CompletedTask;

    private bool CanOpenInstallFolder() => SelectedProgram?.Program.InstallLocation is { } p && Directory.Exists(p);

    [RelayCommand(CanExecute = nameof(CanOpenInstallFolder))]
    private void OpenInstallFolder()
    {
        if (SelectedProgram?.Program.InstallLocation is { } path) _host.NavigateTo(path);
    }

    private async Task ScanLeftoversAsync(InstalledProgram program, bool afterUninstall)
    {
        var (folders, keyExists) = await Task.Run(() => (
            _policy.CandidateFolders(program).Where(Directory.Exists).ToList(),
            ProgramRegistry.Exists(program.Scope, program.KeyName)));

        Leftovers.Clear();
        foreach (var folder in folders) Leftovers.Add(new LeftoverRow { Display = folder, Kind = L.T("폴더"), Folder = folder });
        if (keyExists) Leftovers.Add(new LeftoverRow { Display = program.RegistryPath, Kind = L.T("레지스트리"), Key = program });

        if (Leftovers.Count == 0)
        {
            ClearLeftovers();
            Status = afterUninstall ? L.F("'{0}'을(를) 제거했습니다. 남은 항목이 없습니다.", program.Name) : L.T("지울 항목이 없습니다.");
            return;
        }

        LeftoverProgram = program;
        LeftoverNote = afterUninstall && keyExists
            ? L.T("프로그램이 아직 등록돼 있습니다. 제거를 취소했거나 아직 진행 중이면 지우지 마세요.")
            : afterUninstall
                ? L.T("제거 프로그램이 남긴 항목입니다. 지울 것을 고르세요.")
                : L.T("제거 프로그램을 실행하지 않고 지웁니다. 프로그램 파일과 등록 정보만 지우므로, 서비스·드라이버가 있는 프로그램은 먼저 '제거'를 시도하세요.");
        Status = L.F("남은 항목 {0}개를 찾았습니다.", Leftovers.Count);
    }

    [RelayCommand]
    private void ClearLeftovers()
    {
        Leftovers.Clear();
        LeftoverProgram = null;
        LeftoverNote = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RemoveLeftoversAsync()
    {
        var chosen = Leftovers.Where(l => l.IsChecked).ToList();
        if (chosen.Count == 0)
        {
            Status = L.T("지울 항목을 고르세요.");
            return;
        }

        var list = string.Join("\n", chosen.Take(8).Select(l => "• " + l.Display)) + (chosen.Count > 8 ? "\n…" : string.Empty);
        if (!_host.Confirm(L.F("다음 {0}개 항목을 영구 삭제합니다. 되돌릴 수 없습니다.\n\n{1}", chosen.Count, list), L.T("남은 항목 삭제"))) return;

        var token = Begin(L.T("남은 항목을 지우는 중…"));
        var removed = 0;
        var failed = new List<string>();
        var elevated = new LeftoverRequest();
        try
        {
            foreach (var row in chosen)
            {
                if (row.Folder is { } folder)
                {
                    if (_policy.IsProtected(folder))
                    {
                        failed.Add(folder);
                        continue;
                    }

                    await Task.Run(() => TreeDeleter.Delete(folder), token);
                    if (!Directory.Exists(folder)) removed++;
                    else if (_policy.CanDeleteElevated(folder)) elevated.Folders.Add(folder);
                    else failed.Add(folder);
                }
                else if (row.Key is { } key)
                {
                    if (ProgramRegistry.Delete(key.Scope, key.KeyName)) removed++;
                    else if (!key.IsPerUser) elevated.Keys.Add(new LeftoverKey { Scope = key.Scope, KeyName = key.KeyName });
                    else failed.Add(row.Display);
                }
            }

            if (elevated.Folders.Count + elevated.Keys.Count > 0)
            {
                Status = L.T("관리자 권한으로 지우는 중…");
                var result = await _host.RunElevatedAsync(SystemCleanerElevated.Operation, JsonSerializer.Serialize(elevated), token);
                if (result.Cancelled)
                {
                    failed.AddRange(elevated.Folders);
                    failed.AddRange(elevated.Keys.Select(k => k.KeyName));
                    _host.ShowNotice(L.T("관리자 권한을 거부해 일부 항목은 지우지 않았습니다."));
                }
                else if (result.Succeeded && JsonSerializer.Deserialize<LeftoverResponse>(result.Output!) is { } response)
                {
                    removed += response.Removed.Count;
                    failed.AddRange(response.Failed);
                    failed.AddRange(response.Rejected);
                }
                else
                {
                    _host.ShowError(result.Error ?? L.T("관리자 권한 작업이 실패했습니다."));
                }
            }
        }
        catch (OperationCanceledException)
        {
            Status = L.T("취소했습니다.");
            return;
        }
        catch (JsonException ex)
        {
            _host.ShowError(ex.Message);
        }
        finally
        {
            Finish();
        }

        ClearLeftovers();
        await LoadProgramsAsync();
        Status = failed.Count == 0
            ? L.F("남은 항목 {0}개를 지웠습니다.", removed)
            : L.F("{0}개 지움, {1}개는 사용 중이거나 권한이 없어 남았습니다: {2}", removed, failed.Count, string.Join(", ", failed.Take(3)));
    }

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes:N0} B" : $"{value:0.#} {units[unit]}";
    }
}
