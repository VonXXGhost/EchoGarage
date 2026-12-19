using System.IO;
using System.Windows;
using EchoGarage.App.Services;
using EchoGarage.App.ViewModels;
using EchoGarage.App.Views;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;

namespace EchoGarage.App.Services;

/// <summary>
/// Runs a conversion batch for a preset: plans output paths, resolves conflicts,
/// drives the progress window and reports the result back to the user.
/// </summary>
public sealed class ConversionCoordinator
{
    private const long ProgressReportIntervalMs = 60;

    private readonly AppHost _host;
    private readonly MainViewModel _vm;
    private readonly IDialogService _dialogs;
    private readonly Window _owner;
    private bool _preparing;
    private bool _running;
    private ConversionProgressWindow? _window;
    private CancellationTokenSource? _activeBatchCts;

    public bool IsRunning => _running || _preparing;

    public void CancelAndClose()
    {
        try
        {
            _activeBatchCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already finished.
        }

        if (_window is { IsLoaded: true } window)
        {
            try
            {
                window.Close();
            }
            catch
            {
                // Best effort during shutdown.
            }
        }
    }

    public ConversionCoordinator(AppHost host, MainViewModel vm, IDialogService dialogs, Window owner)
    {
        _host = host;
        _vm = vm;
        _dialogs = dialogs;
        _owner = owner;
    }

    public async Task ConvertWithPresetAsync(string presetId)
    {
        if (_running || _preparing)
        {
            // 同一时间只允许一个批次；重复触发时把已经在跑的进度窗口带到前台。
            _window?.Activate();
            return;
        }

        _preparing = true;
        ConversionPreset? preset;
        ConversionPlan plan;
        List<ConversionResultRowViewModel> rows;
        List<(ConversionPlanItem Item, ConversionPreset Preset, ConversionResultRowViewModel Row)> initialBatch;
        try
        {
            preset = _vm.Settings.ConversionPresets.FirstOrDefault(item => item.Id == presetId);
            if (preset is null)
            {
                return;
            }

            var tracks = _vm.GetFileOperationTargets().Select(row => row.Track).ToList();
            if (tracks.Count == 0)
            {
                _dialogs.Info("请先在列表中选择要转换的歌曲。");
                return;
            }

            plan = ConversionPlanner.Plan(tracks, preset, File.Exists, _host.Media.ResolvePlayablePath);
            if (plan.ConflictCount > 0)
            {
                var choice = _dialogs.ShowConversionConflict(plan.ConflictCount);
                switch (choice)
                {
                    case ConversionConflictChoice.Cancel:
                        return;
                    case ConversionConflictChoice.OverwriteAll:
                        ConversionPlanner.ApplyConflictPolicy(plan, ConversionConflictPolicy.Overwrite, File.Exists, _host.Media.ResolvePlayablePath);
                        break;
                    case ConversionConflictChoice.SkipConflicts:
                        ConversionPlanner.ApplyConflictPolicy(plan, ConversionConflictPolicy.Skip, File.Exists, _host.Media.ResolvePlayablePath);
                        break;
                    case ConversionConflictChoice.RenameAll:
                        ConversionPlanner.ApplyConflictPolicy(plan, ConversionConflictPolicy.Rename, File.Exists, _host.Media.ResolvePlayablePath);
                        break;
                }
            }

            var items = plan.Items.Where(item => !item.Skipped).ToList();
            if (items.Count == 0)
            {
                _dialogs.Info("没有可转换的文件。");
                return;
            }

            var presetsByPath = await ResolveResamplePresetsAsync(preset, items);
            if (presetsByPath is null)
            {
                _vm.SetStatus("转换已取消。");
                return;
            }

            CloseCompletedWindow();

            rows = new List<ConversionResultRowViewModel>(plan.Items.Count);
            var rowsByItem = new Dictionary<ConversionPlanItem, ConversionResultRowViewModel>();
            foreach (var planItem in plan.Items)
            {
                var row = new ConversionResultRowViewModel(planItem);
                rows.Add(row);
                rowsByItem[planItem] = row;
            }

            initialBatch = items
                .Select(item => (
                    Item: item,
                    Preset: presetsByPath.TryGetValue(item.Track.Path, out var resolvedPreset) ? resolvedPreset : preset,
                    Row: rowsByItem[item]))
                .ToList();
        }
        finally
        {
            _preparing = false;
        }

        var window = new ConversionProgressWindow(preset.Name, rows) { Owner = _owner };
        CancellationTokenSource? batchCts = null;
        List<(ConversionPlanItem Item, ConversionPreset Preset, ConversionResultRowViewModel Row)> failedItems = [];
        EventHandler? onCancelRequested = null;
        EventHandler? onRetryFailedRequested = null;
        EventHandler? onClosed = null;

        onCancelRequested = (_, _) => batchCts?.Cancel();
        onRetryFailedRequested = async (_, _) =>
        {
            if (_running || _preparing || failedItems.Count == 0)
            {
                return;
            }

            var retryBatch = failedItems.ToList();
            foreach (var entry in retryBatch)
            {
                entry.Row.Running = false;
                entry.Row.Failed = false;
                entry.Row.Warning = false;
                entry.Row.Muted = false;
                entry.Row.Status = "等待中";
            }

            window.BeginRetry(retryBatch.Count);
            try
            {
                failedItems = await RunConversionBatchAsync(
                    window,
                    preset,
                    retryBatch,
                    initialSkippedCount: 0,
                    cts => batchCts = cts);
            }
            catch (Exception ex)
            {
                _host.Logger.Error("Conversion retry failed unexpectedly", ex);
                _dialogs.Error($"重试失败项时出错：{ex.Message}", "转换失败");
            }
        };
        onClosed = (_, _) =>
        {
            window.CancelRequested -= onCancelRequested;
            window.RetryFailedRequested -= onRetryFailedRequested;
            window.Closed -= onClosed;
            batchCts?.Cancel();
            if (ReferenceEquals(_window, window))
            {
                _window = null;
            }
        };

        window.CancelRequested += onCancelRequested;
        window.RetryFailedRequested += onRetryFailedRequested;
        window.Closed += onClosed;
        _window = window;
        window.Show();

        var initialSkippedCount = plan.Items.Count(item => item.Skipped);
        failedItems = await RunConversionBatchAsync(
            window,
            preset,
            initialBatch,
            initialSkippedCount,
            cts => batchCts = cts);
    }

    private async Task<List<(ConversionPlanItem Item, ConversionPreset Preset, ConversionResultRowViewModel Row)>> RunConversionBatchAsync(
        ConversionProgressWindow window,
        ConversionPreset preset,
        IReadOnlyList<(ConversionPlanItem Item, ConversionPreset Preset, ConversionResultRowViewModel Row)> batch,
        int initialSkippedCount,
        Action<CancellationTokenSource?> setBatchCts)
    {
        _running = true;
        var cancellation = new CancellationTokenSource();
        _activeBatchCts = cancellation;
        setBatchCts(cancellation);

        var results = new List<(ConversionPlanItem Item, ConversionPreset Preset, ConversionResultRowViewModel Row, ConversionResult Result)>(batch.Count);
        var fractions = new double[batch.Count];
        var completedCount = 0;
        var lastReportTick = 0L;
        var progressGate = new object();
        var parallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
        var cancelled = false;
        try
        {
            var indexedItems = batch.Select((entry, index) => (Entry: entry, Index: index));
            await Parallel.ForEachAsync(indexedItems, new ParallelOptions
            {
                MaxDegreeOfParallelism = parallelism,
                CancellationToken = cancellation.Token
            }, async (indexed, token) =>
            {
                var ((item, itemPreset, row), currentIndex) = indexed;
                var fileName = MediaPath.DisplayFileName(item.Track.Path);
                _ = _owner.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        row.MarkRunning();
                    }
                }));

                var progress = new Progress<ConversionProgress>(report =>
                {
                    double overall;
                    int done;
                    var shouldDispatch = false;
                    var now = Environment.TickCount64;
                    lock (progressGate)
                    {
                        fractions[currentIndex] = report.Fraction >= 0 ? Math.Clamp(report.Fraction, 0, 1) : 0;
                        overall = batch.Count > 0 ? fractions.Sum() / batch.Count : 0;
                        done = completedCount;
                        if (report.Stage == ConversionStage.Done || now - lastReportTick >= ProgressReportIntervalMs)
                        {
                            lastReportTick = now;
                            shouldDispatch = true;
                        }
                    }

                    if (shouldDispatch)
                    {
                        window.ReportBatch(done, batch.Count, overall, fileName, report.Stage, report.Detail);
                    }
                });

                var result = await _host.Converter.ConvertAsync(
                    new ConversionRequest(item.Track.Path, item.OutputPath, itemPreset, _host.Settings.Current.Encoders),
                    progress,
                    token);

                double overallAfter;
                int doneAfter;
                lock (progressGate)
                {
                    results.Add((item, itemPreset, row, result));
                    fractions[currentIndex] = 1.0;
                    completedCount++;
                    doneAfter = completedCount;
                    overallAfter = batch.Count > 0 ? fractions.Sum() / batch.Count : 1.0;
                    lastReportTick = Environment.TickCount64;
                }

                _ = _owner.Dispatcher.BeginInvoke(new Action(() => row.ApplyResult(result)));
                window.ReportBatch(doneAfter, batch.Count, overallAfter, fileName, ConversionStage.Done, null);
            });
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        finally
        {
            _activeBatchCts = null;
            setBatchCts(null);
            cancelled = cancelled || cancellation.IsCancellationRequested;
            cancellation.Dispose();
            if (cancelled)
            {
                foreach (var entry in batch)
                {
                    if (entry.Row.IsPending)
                    {
                        entry.Row.MarkCancelled();
                    }
                }
            }

            _running = false;
        }

        var summaryResults = results.Select(entry => (entry.Item, entry.Result)).ToList();
        var failedItems = results
            .Where(entry => !entry.Result.Success && !entry.Result.Skipped)
            .Select(entry => (entry.Item, entry.Preset, entry.Row))
            .ToList();
        var outputDirectory = batch
            .Select(entry => Path.GetDirectoryName(entry.Item.OutputPath))
            .FirstOrDefault(dir => !string.IsNullOrWhiteSpace(dir));

        ReportSummary(window, preset, summaryResults, initialSkippedCount, cancelled);
        window.SetCompletionActions(outputDirectory, failedItems.Count > 0);
        return failedItems;
    }

    /// <summary>
    /// 批次结束后的结果窗口保持打开供查看；下一次转换开始前先关掉上一批的结果窗口，避免窗口堆叠。
    /// </summary>
    private void CloseCompletedWindow()
    {
        var window = _window;
        if (window is null || window.IsRunning)
        {
            return;
        }

        _window = null;
        window.Close();
    }

    /// <summary>
    /// Offers downsampling when a lossy preset would otherwise receive sources above 48 kHz.
    /// Returns null when the user cancels (the batch must not start). The returned map contains
    /// the preset to use for every above-limit item; all other items keep the batch preset.
    /// </summary>
    private async Task<Dictionary<string, ConversionPreset>?> ResolveResamplePresetsAsync(
        ConversionPreset preset,
        IReadOnlyList<ConversionPlanItem> items)
    {
        var presets = new Dictionary<string, ConversionPreset>(StringComparer.OrdinalIgnoreCase);
        if (!ConversionResamplePolicy.IsLossyFormat(preset.Format) ||
            ConversionResamplePolicy.HasExplicitResample(preset))
        {
            return presets;
        }

        _vm.SetStatus($"正在检查 {items.Count} 个文件的采样率…");
        var candidates = await Task.Run(() =>
        {
            var found = new List<(ConversionPlanItem Item, int SampleRate)>();
            foreach (var item in items)
            {
                var sampleRate = _host.Converter.TryProbeSampleRate(item.Track.Path);
                if (sampleRate is int rate && ConversionResamplePolicy.NeedsDownsamplePrompt(preset, rate))
                {
                    found.Add((item, rate));
                }
            }

            return found;
        });

        if (candidates.Count == 0)
        {
            return presets;
        }

        var targetRate = ConversionResamplePolicy.LossySampleRateLimit;
        var first = candidates[0];
        var firstChoice = _dialogs.ShowConversionResamplePrompt(new ConversionResamplePrompt(
            MediaPath.DisplayFileName(first.Item.Track.Path),
            preset.Format,
            first.SampleRate,
            targetRate));

        if (firstChoice == ConversionResampleChoice.Cancel)
        {
            return null;
        }

        var downsamplePreset = ConversionResamplePolicy.WithDownsample(preset);
        var firstDownsampled = firstChoice == ConversionResampleChoice.Downsample;
        var firstPreset = firstDownsampled ? downsamplePreset : preset;
        presets[first.Item.Track.Path] = firstPreset;

        var remaining = candidates.Skip(1).ToList();
        var sameAsFirstForRemaining = false;
        if (remaining.Count > 0)
        {
            var scopeChoice = _dialogs.ShowConversionResampleScopePrompt(new ConversionResampleScopePrompt(
                remaining.Count,
                remaining.Take(3).Select(entry => MediaPath.DisplayFileName(entry.Item.Track.Path)).ToList(),
                preset.Format,
                targetRate,
                firstDownsampled));

            if (scopeChoice == ConversionResampleScopeChoice.Cancel)
            {
                return null;
            }

            sameAsFirstForRemaining = scopeChoice == ConversionResampleScopeChoice.SameAsFirst;
            var remainingPreset = sameAsFirstForRemaining
                ? firstPreset
                : (firstDownsampled ? preset : downsamplePreset);
            foreach (var entry in remaining)
            {
                presets[entry.Item.Track.Path] = remainingPreset;
            }
        }

        var remainingDownsampled = remaining.Count > 0 &&
            (sameAsFirstForRemaining ? firstDownsampled : !firstDownsampled);
        var downsampleCount = (firstDownsampled ? 1 : 0) + (remainingDownsampled ? remaining.Count : 0);
        _host.Logger.Info(
            $"Conversion resample decisions: preset={preset.Name}, format={preset.Format}, downsample={downsampleCount}, keepSource={candidates.Count - downsampleCount}.");
        return presets;
    }

    public Task OpenSettingsAsync()
    {
        var result = _dialogs.EditConversionSettings(_vm.Settings.ConversionPresets);
        if (result is not null)
        {
            _vm.ApplyConversionSettings(result.Presets);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 批次结束后把结果写进窗口列表与状态栏。不再弹出完成提示：成功 / 跳过 / 失败
    /// 与失败原因都留在 <see cref="ConversionProgressWindow"/> 的列表里。
    /// </summary>
    private void ReportSummary(
        ConversionProgressWindow window,
        ConversionPreset preset,
        IReadOnlyList<(ConversionPlanItem Item, ConversionResult Result)> results,
        int initialSkippedCount,
        bool cancelled)
    {
        var succeeded = results.Count(entry => entry.Result.Success);
        var failed = results.Count(entry => !entry.Result.Success && !entry.Result.Skipped);
        var skipped = initialSkippedCount + results.Count(entry => entry.Result.Skipped);

        // 只列出非零项：全成功时不再出现“失败 0 个 / 跳过 0 个”的噪音。
        var parts = new List<string>(3);
        if (succeeded > 0)
        {
            parts.Add($"成功 {succeeded} 个");
        }

        if (failed > 0)
        {
            parts.Add($"失败 {failed} 个");
        }

        if (skipped > 0)
        {
            parts.Add($"跳过 {skipped} 个");
        }

        var detail = parts.Count == 0 ? "没有文件被转换" : string.Join("，", parts);
        var summary = cancelled ? $"已取消 · {detail}。" : $"{detail}。";

        var hint = cancelled
            ? "未转换的文件保持原样，可重新选择后再次转换。"
            : failed > 0
                ? $"预设“{preset.Name}”的结果如上，失败原因见「状态」列。"
                : succeeded > 0
                    ? $"预设“{preset.Name}”的结果如上，输出文件已写入目标位置。"
                    : "没有文件被转换。";

        _host.Logger.Info(
            $"Conversion batch finished: preset={preset.Name}, succeeded={succeeded}, failed={failed}, skipped={skipped}, cancelled={cancelled}.");
        _vm.SetStatus(cancelled ? $"转换已取消：{detail}。" : $"转换完成：{detail}。");
        window.Complete(summary, hint, cancelled);
    }
}
