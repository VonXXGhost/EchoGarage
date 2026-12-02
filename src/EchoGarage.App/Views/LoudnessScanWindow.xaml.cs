using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Models;

namespace EchoGarage.App.Views;

/// <summary>
/// 响度扫描窗口（ADR-028 §3.4）：非模态，打开后自动开始分析，只读展示结果。
/// 窗口本身不持有分析逻辑，进度与结果行由 <see cref="LoudnessCoordinator"/> 驱动。
/// </summary>
public partial class LoudnessScanWindow : ThemedWindow
{
    private bool _running;
    private bool _closeRequested;
    private bool _cancelRequested;

    public LoudnessScanWindow(IReadOnlyList<LoudnessScanRowViewModel> rows)
    {
        InitializeComponent();
        Rows = new ObservableCollection<LoudnessScanRowViewModel>(rows);
        ScanGrid.ItemsSource = Rows;
        Closing += OnClosing;
    }

    public ObservableCollection<LoudnessScanRowViewModel> Rows { get; }

    public bool IsScanning => _running;

    public event EventHandler? CancelRequested;

    public event EventHandler? RescanRequested;

    public event EventHandler<Track>? AdjustRequested;

    public void ReplaceRows(IReadOnlyList<LoudnessScanRowViewModel> rows)
    {
        Rows.Clear();
        foreach (var row in rows)
        {
            Rows.Add(row);
        }
    }

    public void BeginScan(int count)
    {
        _running = true;
        _closeRequested = false;
        _cancelRequested = false;

        Title = "响度计算";
        CurrentFileText.Text = count == 0 ? "没有可分析的文件。" : $"已选择 {count} 个文件，准备开始…";
        PercentText.Text = "0%";
        ScanProgress.IsIndeterminate = false;
        ScanProgress.Value = 0;
        SummaryText.Text = string.Empty;
        CancelButton.Content = "取消";
        CancelButton.IsEnabled = count > 0;
        RescanButton.IsEnabled = false;
        ExportCsvButton.IsEnabled = false;
    }

    /// <summary>更新当前文件在总任务中的进度。<paramref name="fileFraction"/> 为 -1 时按 0 处理。</summary>
    public void ReportFile(int index, int count, string fileName, double fileFraction)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ReportFile(index, count, fileName, fileFraction)));
            return;
        }

        if (!_running)
        {
            return;
        }

        var fraction = fileFraction >= 0 ? Math.Clamp(fileFraction, 0, 1) : 0;
        var overall = count > 0 ? Math.Clamp((index + fraction) / count, 0, 1) : 0;
        ScanProgress.IsIndeterminate = false;
        ScanProgress.Value = overall * 100;
        PercentText.Text = $"{overall * 100:0}%";
        CurrentFileText.Text = $"正在分析 {index + 1}/{count}：{fileName}";
    }

    /// <summary>并发响度扫描的总进度汇报；可从任意线程调用。</summary>
    public void ReportBatch(int completed, int total, double overallFraction, string activeLabel)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() =>
                ReportBatch(completed, total, overallFraction, activeLabel)));
            return;
        }

        if (!_running)
        {
            return;
        }

        var overall = double.IsFinite(overallFraction) ? Math.Clamp(overallFraction, 0, 1) : 0;
        ScanProgress.IsIndeterminate = false;
        ScanProgress.Value = overall * 100;
        PercentText.Text = $"{overall * 100:0}%";
        CurrentFileText.Text = $"正在并发分析（已完成 {completed}/{total}）：{activeLabel}";
    }

    /// <summary>分析结束（完成或取消）。若用户此前已请求关闭窗口，则在结束后真正关闭。</summary>
    public void Complete(string summary, bool canceled)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => Complete(summary, canceled)));
            return;
        }

        _running = false;
        ScanProgress.IsIndeterminate = false;
        if (!canceled)
        {
            ScanProgress.Value = 100;
            PercentText.Text = "100%";
        }

        CurrentFileText.Text = canceled ? "已取消。" : "分析完成。";
        SummaryText.Text = summary;
        CancelButton.IsEnabled = false;
        RescanButton.IsEnabled = true;
        ExportCsvButton.IsEnabled = !_running && Rows.Count > 0;

        if (_closeRequested)
        {
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => RequestCancel();

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void OnRescanClick(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            return;
        }

        RescanRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnExportCsvClick(object sender, RoutedEventArgs e)
    {
        if (_running || Rows.Count == 0)
        {
            return;
        }

        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV 文件 (*.csv)|*.csv|所有文件 (*.*)|*.*",
            DefaultExt = ".csv",
            FileName = $"响度计算-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            using var writer = new StreamWriter(dialog.FileName, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            writer.WriteLine("文件名,文件夹,时长,格式,积分响度 (LUFS),LRA (LU),真峰值 (dBTP),采样峰值 (dBFS),状态");
            foreach (var row in Rows)
            {
                writer.WriteLine(string.Join(',',
                    EscapeCsv(row.FileName),
                    EscapeCsv(row.Folder),
                    EscapeCsv(row.DurationText),
                    EscapeCsv(row.FormatText),
                    EscapeCsv(row.IntegratedText),
                    EscapeCsv(row.LoudnessRangeText),
                    EscapeCsv(row.TruePeakText),
                    EscapeCsv(row.SamplePeakText),
                    EscapeCsv(row.Status)));
            }
        }
        catch (Exception ex)
        {
            ThemedMessageWindow.Show(
                this,
                $"导出 CSV 失败：{ex.Message}",
                "导出失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void OnCopySelectedRowsClick(object sender, RoutedEventArgs e)
    {
        var targets = ScanGrid.SelectedItems.OfType<LoudnessScanRowViewModel>().ToList();
        if (targets.Count == 0)
        {
            targets = Rows.ToList();
        }

        if (targets.Count == 0)
        {
            return;
        }

        var lines = targets.Select(row => string.Join('\t',
            row.FileName,
            row.Folder,
            row.DurationText,
            row.FormatText,
            row.IntegratedText,
            row.LoudnessRangeText,
            row.TruePeakText,
            row.SamplePeakText,
            row.Status));

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, lines));
        }
        catch
        {
            // Clipboard locked by another process.
        }
    }

    private void OnAdjustSelectedRowClick(object sender, RoutedEventArgs e)
    {
        if (ScanGrid.SelectedItem is LoudnessScanRowViewModel row)
        {
            AdjustRequested?.Invoke(this, row.Track);
        }
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.IndexOfAny([',', '"', '\r', '\n']) < 0)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }

    private void RequestCancel()
    {
        if (!_running || _cancelRequested)
        {
            return;
        }

        _cancelRequested = true;
        CancelButton.IsEnabled = false;
        CancelButton.Content = "正在取消…";
        CurrentFileText.Text = "正在取消，请稍候…";
        CancelRequested?.Invoke(this, EventArgs.Empty);
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_running)
        {
            return;
        }

        e.Cancel = true;
        _closeRequested = true;
        RequestCancel();
    }
}
