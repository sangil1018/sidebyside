using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace SideBySide.Modules.SystemCleaner;

public partial class SystemCleanerView : UserControl
{
    private readonly SystemCleanerViewModel _vm;

    public SystemCleanerView(SystemCleanerViewModel vm)
    {
        InitializeComponent();
        DataContext = _vm = vm;
    }

    private IReadOnlyList<RecycledRow> SelectedRecycled => RecycleList.SelectedItems.Cast<RecycledRow>().ToList();

    private void OnRestore(object sender, RoutedEventArgs e) => _ = _vm.RestoreAsync(SelectedRecycled);

    private void OnDeletePermanently(object sender, RoutedEventArgs e) => _ = _vm.DeletePermanentlyAsync(SelectedRecycled);

    private void OnProgramDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: ProgramRow } && _vm.UninstallCommand.CanExecute(null)) _vm.UninstallCommand.Execute(null);
    }

    private void OnRecycleHeaderClick(object sender, RoutedEventArgs e) => SortBy(RecycleList, e, new Dictionary<int, string>
    {
        [0] = nameof(RecycledRow.Name), [1] = nameof(RecycledRow.Folder), [2] = nameof(RecycledRow.Deleted), [3] = nameof(RecycledRow.Size),
    });

    private void OnProgramHeaderClick(object sender, RoutedEventArgs e) => SortBy(ProgramList, e, new Dictionary<int, string>
    {
        [0] = nameof(ProgramRow.Name), [1] = nameof(ProgramRow.Publisher), [2] = nameof(ProgramRow.Size), [3] = "Program.InstallDate", [4] = nameof(ProgramRow.Version),
    });

    /// <summary>열 머리글을 누르면 그 열로 정렬 (같은 열을 다시 누르면 반대로).</summary>
    private static void SortBy(ListView list, RoutedEventArgs e, IReadOnlyDictionary<int, string> properties)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || list.View is not GridView grid) return;
        if (!properties.TryGetValue(grid.Columns.IndexOf(column), out var property)) return;

        var view = CollectionViewSource.GetDefaultView(list.ItemsSource);
        var current = view.SortDescriptions.FirstOrDefault();
        var direction = current.PropertyName == property && current.Direction == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(property, direction));
    }
}
