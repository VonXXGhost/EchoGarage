using System.Windows.Data;

namespace EchoGarage.App.ViewModels;

public sealed partial class MainViewModel
{
    /// <summary>
    /// 手动刷新某一行的歌曲封面缓存：丢弃磁盘 / 内存中的旧封面并立即重新读取文件。
    /// 用于用户在软件外替换了内嵌封面或目录封面（cover.jpg 等）后界面仍显示旧图的场景。
    /// </summary>
    public async Task RefreshRowCoverCacheAsync(TrackRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        var coverKey = row.Track.CoverKey;
        if (string.IsNullOrWhiteSpace(coverKey))
        {
            SetStatus("这条记录没有封面缓存可刷新。");
            return;
        }

        // 只重载已经解码出来的行 + 用户点中的行，其余行等滚动到可见时自然会走新缓存。
        var affected = Tracks
            .Where(r => string.Equals(r.Track.CoverKey, coverKey, StringComparison.Ordinal)
                        && (r.CoverImage is not null || ReferenceEquals(r, row)))
            .ToList();
        if (affected.Count == 0)
        {
            affected.Add(row);
        }

        try
        {
            await InvalidateAndReloadCoverAsync(coverKey, affected, reloadGroupCovers: true);
            _host.Logger.Info($"Cover cache refreshed (row): key={coverKey}, rows={affected.Count}");
            SetStatus(affected.Any(r => r.CoverImage is not null)
                ? "已刷新歌曲封面缓存。"
                : "已重新读取歌曲封面，未找到可用封面。");
        }
        catch (Exception ex)
        {
            _host.Logger.Error($"Cover cache refresh failed (row): key={coverKey}", ex);
            SetStatus("刷新歌曲封面缓存失败，详情见日志。");
        }
    }

    /// <summary>
    /// 手动刷新一个分组（相册组）的封面缓存：失效组内所有不同封面键，
    /// 并刷新组头以及当前已加载到界面上的行封面。
    /// </summary>
    public async Task RefreshGroupCoverCacheAsync(TrackRowViewModel groupAnchor)
    {
        ArgumentNullException.ThrowIfNull(groupAnchor);

        var groupKey = groupAnchor.AlbumGroupKey;
        var groupRows = Tracks
            .Where(r => string.Equals(r.AlbumGroupKey, groupKey, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (groupRows.Count == 0)
        {
            groupRows.Add(groupAnchor);
        }

        var coverKeys = groupRows
            .Select(r => r.Track.CoverKey)
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (coverKeys.Count == 0)
        {
            SetStatus("这个分组没有封面缓存可刷新。");
            return;
        }

        try
        {
            foreach (var coverKey in coverKeys)
            {
                var reloadRows = groupRows
                    .Where(r => string.Equals(r.Track.CoverKey, coverKey, StringComparison.Ordinal)
                                && (r.CoverImage is not null || ReferenceEquals(r, groupAnchor)))
                    .ToList();

                // Even when no row is currently realized we must still invalidate the key: the
                // group header itself is loaded from the same disk / memory cache.
                await InvalidateAndReloadCoverAsync(coverKey, reloadRows, reloadGroupCovers: false);
            }

            groupAnchor.GroupCoverImage = null;
            UntrackVisibleGroupCover(groupAnchor);
            await LoadGroupCoverAsync(groupAnchor, force: true);

            _host.Logger.Info(
                $"Cover cache refreshed (group): group={groupKey}, keys={coverKeys.Count}, rows={groupRows.Count}");
            SetStatus(groupAnchor.GroupCoverImage is not null
                ? "已刷新分组封面缓存。"
                : "已重新读取分组封面，未找到可用封面。");
        }
        catch (Exception ex)
        {
            _host.Logger.Error($"Cover cache refresh failed (group): group={groupKey}", ex);
            SetStatus("刷新分组封面缓存失败，详情见日志。");
        }
    }

    private async Task InvalidateAndReloadCoverAsync(
        string coverKey,
        IReadOnlyList<TrackRowViewModel> rows,
        bool reloadGroupCovers = true)
    {
        // 磁盘缓存（FileCoverCache）与内存解码缓存（CoverImageService）是两层独立的缓存，
        // 必须同时失效，否则只删一层仍会立刻从另一层拿到旧图。
        _host.Covers?.Invalidate(coverKey);
        _host.CoverImages.Invalidate(coverKey);

        // 忘掉所有共享同一封面键曲目的柔光取色缓存，防止切换到同专辑其它曲目时沿用旧图配色。
        foreach (var candidate in Tracks)
        {
            if (string.Equals(candidate.Track.CoverKey, coverKey, StringComparison.Ordinal))
            {
                _host.NowPlayingGlow.Forget(BuildGlowCacheKey(candidate.Track));
            }
        }

        var nowPlaying = CurrentRow;
        if (nowPlaying is not null
            && string.Equals(nowPlaying.Track.CoverKey, coverKey, StringComparison.Ordinal))
        {
            // 正在播放页的柔光缓存按“路径 + 封面键 + 文件戳”缓存，封面键不变时要主动忘记，
            // 否则刷新后背景色仍是旧封面的配色。
            _host.NowPlayingGlow.Forget(BuildGlowCacheKey(nowPlaying.Track));
            await ReloadNowPlayingCoverAsync(nowPlaying.Track);
            UpdateNowPlayingMetadata(nowPlaying);
        }

        foreach (var row in rows)
        {
            await LoadRowCoverAsync(row, force: true);
        }

        if (reloadGroupCovers)
        {
            await ReloadAffectedGroupCoversAsync(new HashSet<string>(StringComparer.Ordinal) { coverKey }, null);
        }
    }

    private async Task ReloadAffectedGroupCoversAsync(
        HashSet<string> affectedCoverKeys,
        HashSet<string>? affectedPaths)
    {
        var groupAnchors = new HashSet<TrackRowViewModel>();
        foreach (var candidate in Tracks)
        {
            if (candidate.GroupCoverImage is not null &&
                ((!string.IsNullOrWhiteSpace(candidate.Track.CoverKey) && affectedCoverKeys.Contains(candidate.Track.CoverKey)) ||
                 (affectedPaths is not null && affectedPaths.Contains(candidate.Track.Path))))
            {
                groupAnchors.Add(candidate);
            }
        }

        if (_groupedTracksView.Groups is { Count: > 0 } groups)
        {
            foreach (var item in groups)
            {
                if (item is not CollectionViewGroup group)
                {
                    continue;
                }

                var anchor = group.Items.OfType<TrackRowViewModel>().FirstOrDefault();
                if (anchor is null)
                {
                    continue;
                }

                if ((!string.IsNullOrWhiteSpace(anchor.Track.CoverKey) && affectedCoverKeys.Contains(anchor.Track.CoverKey)) ||
                    (affectedPaths is not null && affectedPaths.Contains(anchor.Track.Path)))
                {
                    groupAnchors.Add(anchor);
                }
            }
        }

        foreach (var anchor in groupAnchors)
        {
            anchor.GroupCoverImage = null;
            UntrackVisibleGroupCover(anchor);
            await LoadGroupCoverAsync(anchor, force: true);
        }
    }
}
