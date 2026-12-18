using EchoGarage.Core.Models;

namespace EchoGarage.Core.Services;

public sealed class ConversionPlanItem
{
    public required Track Track { get; init; }
    public string OutputPath { get; set; } = string.Empty;
    public bool Conflict { get; set; }
    public bool Skipped { get; set; }
    public string? SkipReason { get; set; }
}

public sealed class ConversionPlan
{
    public required ConversionPreset Preset { get; init; }
    public List<ConversionPlanItem> Items { get; } = [];
    public int ConflictCount => Items.Count(item => item.Conflict && !item.Skipped);
    public int ActiveCount => Items.Count(item => !item.Skipped);
}

/// <summary>
/// Pure batch planner: resolves output paths, detects conflicts and applies the
/// fixed conflict policies. The "Ask" policy leaves conflicts flagged so the UI can prompt once.
/// </summary>
public static class ConversionPlanner
{
    public static ConversionPlan Plan(
        IReadOnlyList<Track> tracks,
        ConversionPreset preset,
        Func<string, bool> fileExists,
        Func<string, string>? resolveSourcePath = null)
    {
        var plan = new ConversionPlan { Preset = preset };
        var plannedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var track in tracks)
        {
            var item = new ConversionPlanItem { Track = track };
            plan.Items.Add(item);

            if (track.IsMissing)
            {
                item.Skipped = true;
                item.SkipReason = "源文件缺失";
                continue;
            }

            var outputPath = ConversionNaming.TryResolveOutputPath(preset, track);
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                item.Skipped = true;
                item.SkipReason = "无法确定输出文件夹";
                continue;
            }

            var physicalSource = resolveSourcePath?.Invoke(track.Path);
            var matchesSource = MatchesSource(outputPath, track.Path, physicalSource);
            item.OutputPath = outputPath;
            var conflict = fileExists(outputPath)
                || matchesSource
                || plannedPaths.Contains(outputPath);

            switch (preset.ConflictPolicy)
            {
                case ConversionConflictPolicy.Skip when conflict:
                    item.Skipped = true;
                    item.SkipReason = "目标文件已存在";
                    break;

                case ConversionConflictPolicy.Overwrite:
                    if (matchesSource || plannedPaths.Contains(outputPath))
                    {
                        item.OutputPath = ConversionNaming.MakeUniquePath(
                            outputPath,
                            candidate => fileExists(candidate)
                                || plannedPaths.Contains(candidate)
                                || MatchesSource(candidate, track.Path, physicalSource));
                    }

                    plannedPaths.Add(item.OutputPath);
                    break;

                case ConversionConflictPolicy.Rename:
                    item.OutputPath = ConversionNaming.MakeUniquePath(
                        outputPath,
                        candidate => fileExists(candidate)
                            || plannedPaths.Contains(candidate)
                            || MatchesSource(candidate, track.Path, physicalSource));
                    plannedPaths.Add(item.OutputPath);
                    break;

                case ConversionConflictPolicy.Ask when conflict:
                    item.Conflict = true;
                    plannedPaths.Add(outputPath);
                    break;

                default:
                    plannedPaths.Add(outputPath);
                    break;
            }
        }

        return plan;
    }

    /// <summary>
    /// Applies the policy chosen in the batch conflict dialog to every flagged item.
    /// Overwrite keeps existing files, but never overwrites the source itself.
    /// </summary>
    public static void ApplyConflictPolicy(
        ConversionPlan plan,
        ConversionConflictPolicy policy,
        Func<string, bool> fileExists,
        Func<string, string>? resolveSourcePath = null)
    {
        if (policy == ConversionConflictPolicy.Ask)
        {
            return;
        }

        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan.Items.Where(item => !item.Conflict && !item.Skipped))
        {
            usedPaths.Add(item.OutputPath);
        }

        foreach (var item in plan.Items.Where(item => item.Conflict && !item.Skipped))
        {
            item.Conflict = false;
            var physicalSource = resolveSourcePath?.Invoke(item.Track.Path);

            switch (policy)
            {
                case ConversionConflictPolicy.Skip:
                    item.Skipped = true;
                    item.SkipReason = "目标文件已存在";
                    break;

                case ConversionConflictPolicy.Overwrite:
                    if (MatchesSource(item.OutputPath, item.Track.Path, physicalSource) || usedPaths.Contains(item.OutputPath))
                    {
                        item.OutputPath = ConversionNaming.MakeUniquePath(
                            item.OutputPath,
                            candidate => fileExists(candidate)
                                || usedPaths.Contains(candidate)
                                || MatchesSource(candidate, item.Track.Path, physicalSource));
                    }

                    usedPaths.Add(item.OutputPath);
                    break;

                default:
                    item.OutputPath = ConversionNaming.MakeUniquePath(
                        item.OutputPath,
                        candidate => fileExists(candidate)
                            || usedPaths.Contains(candidate)
                            || MatchesSource(candidate, item.Track.Path, physicalSource));
                    usedPaths.Add(item.OutputPath);
                    break;
            }
        }
    }

    private static bool MatchesSource(string candidate, string trackPath, string? physicalSource) =>
        ConversionNaming.PathsEqual(candidate, trackPath) ||
        (!string.IsNullOrWhiteSpace(physicalSource) && ConversionNaming.PathsEqual(candidate, physicalSource));
}
