using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using NxRecovery.Core;

namespace NxRecovery.Desktop;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Loaded += (_, _) => { _vm.DetectEnvironment(); _vm.LoadHistory(); };
        Drop += OnDrop;
        DragOver += (_, e) => { e.Effects = DroppedPrt(e) is null || !_vm.Idle ? DragDropEffects.None : DragDropEffects.Copy; e.Handled = true; };
        ((INotifyCollectionChanged)_vm.Log).CollectionChanged += (_, e) =>
        {
            // Deferred: scrolling inside CollectionChanged would make the grid measure items it has not
            // been told about yet ("ItemsControl is inconsistent with its items source").
            if (e.Action == NotifyCollectionChangedAction.Add)
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
                {
                    if (_vm.Log.Count > 0) LogGrid.ScrollIntoView(_vm.Log[^1]);
                });
        };
        Closing += (_, e) =>
        {
            if (!_vm.Busy) return;
            if (MessageBox.Show(this, "A recovery job is running. Cancel it and close?", Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                e.Cancel = true;
            else _vm.Cancel();
        };
    }

    static string? DroppedPrt(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } f && f[0].EndsWith(".prt", StringComparison.OrdinalIgnoreCase) ? f[0] : null;

    void OnDrop(object sender, DragEventArgs e)
    {
        if (!_vm.Idle || DroppedPrt(e) is not { } p) return;
        _vm.SourcePath = p;
    }

    static string? PickPrt(string title)
    {
        var d = new OpenFileDialog { Title = title, Filter = "NX part (*.prt)|*.prt|All files (*.*)|*.*", CheckFileExists = true };
        return d.ShowDialog() == true ? d.FileName : null;
    }

    void BrowseSource_Click(object s, RoutedEventArgs e) { if (PickPrt("NX 12-saved part to recover (read only)") is { } p) _vm.SourcePath = p; }
    void BrowseReference_Click(object s, RoutedEventArgs e) { if (PickPrt("Original NX 10 part (validation reference only)") is { } p) _vm.ReferencePath = p; }
    void ClearReference_Click(object s, RoutedEventArgs e) => _vm.ReferencePath = "";
    void BrowseJobs_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Folder for recovery jobs", InitialDirectory = Directory.Exists(_vm.JobsRoot) ? _vm.JobsRoot : "" };
        if (d.ShowDialog() == true) _vm.JobsRoot = d.FolderName;
    }
    void Redetect_Click(object s, RoutedEventArgs e) => _vm.DetectEnvironment();

    async void Run_Click(object s, RoutedEventArgs e)
    {
        if (!File.Exists(_vm.SourcePath.Trim())) { MessageBox.Show(this, "The source part does not exist.", Title); return; }
        if (_vm.ReferencePath.Trim().Length > 0 && !File.Exists(_vm.ReferencePath.Trim())) { MessageBox.Show(this, "The NX 10 reference part does not exist.", Title); return; }
        await _vm.RunAsync();
    }
    void Cancel_Click(object s, RoutedEventArgs e) => _vm.Cancel();

    // Phase 6: batch
    void BrowseBatchFolder_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFolderDialog { Title = "Folder of NX 12-saved parts (every .prt is recovered; files are only read)" };
        if (d.ShowDialog() == true) _vm.BatchInput = d.FolderName;
    }
    void BrowseBatchList_Click(object s, RoutedEventArgs e)
    {
        var d = new OpenFileDialog { Title = "List of parts: one per line, source[TAB reference]", Filter = "Part lists (*.tsv;*.txt)|*.tsv;*.txt|All files (*.*)|*.*", CheckFileExists = true };
        if (d.ShowDialog() == true) _vm.BatchInput = d.FileName;
    }
    async void RunBatch_Click(object s, RoutedEventArgs e) => await _vm.RunBatchAsync();
    void OpenBatchReport_Click(object s, RoutedEventArgs e) => Shell(_vm.BatchReport);
    void BatchRow_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: BatchRow r })
            Shell(r.ReportHtml is { } p && File.Exists(p) ? p : r.JobDirectory);
    }

    void OpenReport_Click(object s, RoutedEventArgs e) => Shell(_vm.ReportHtml);
    void ShowOutput_Click(object s, RoutedEventArgs e) { if (_vm.OutputPart is { } p) Process.Start("explorer.exe", $"/select,\"{p}\""); }
    void OpenJob_Click(object s, RoutedEventArgs e) => Shell(_vm.JobDirectory);

    void History_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: JobRow j })
            Shell(j.ReportHtml is { } r && File.Exists(r) ? r : j.JobDirectory);
    }

    static void Shell(string? path)
    {
        if (path is null || !(File.Exists(path) || Directory.Exists(path))) return;
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }
}
