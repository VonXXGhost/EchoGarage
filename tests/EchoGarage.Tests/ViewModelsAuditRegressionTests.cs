using System.Collections.Specialized;
using System.ComponentModel;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Data;
using Selector = System.Windows.Controls.Primitives.Selector;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EchoGarage.App;
using EchoGarage.App.Services;
using EchoGarage.App.ViewModels;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Configuration;
using Microsoft.Data.Sqlite;

namespace EchoGarage.Tests;

/// <summary>
/// ViewModel 与状态并发审计回归测试：覆盖配置导入 Settings 委托与属性同步、删除当前播放列表不覆盖
/// LibraryLayout、切换来源按目标布局预排序、ReapplySort 无多余刷新、搜索预分词与可见数同步、
/// 刷新保留多选与 SelectedRowsRestored 事件、退出正在播放页释放列表快照、组封面账本取消追踪、
/// 大小写不敏感专辑分组、随机播完新一轮保全部曲目、Dispose 幂等性，以及 WebTagSearchViewModel 的
/// 缺失文件过滤、切换源/专辑组取消与过期异常抑制、并行缩略图解码。
/// </summary>
public sealed class ViewModelsAuditRegressionTests
{
    // =====================================================================
    // 1. MainViewModel: Settings delegation & sync after ImportConfigurationAsync (BUG-06)
    // =====================================================================

    [Fact]
    public Task MainViewModel_ImportConfiguration_DelegatesSettingsAndSyncsViewModelProperties() =>
        RunWithHostAsync(async (host, vm, dialogs, rootDir) =>
        {
            var previousTheme = ThemeManager.Current;
            try
            {
                var importedSettings = new AppSettings
                {
                    Theme = ThemeKind.MidnightVinyl,
                    ShowAlbumPanel = false,
                    PlaybackMode = PlaybackMode.Shuffle,
                    SeekBarMode = SeekBarMode.Slider,
                    VolumeCeilings = new OutputVolumeCeilings { Shared = 0.65, Exclusive = 0.45 },
                    LibraryLayout = MakeLayout(nameof(TrackRowViewModel.Artist), descending: true, groupCoverSize: 140),
                    ColumnPresets = [ColumnPreset.FromLayout("Demo Preset", ViewLayoutFactory.CreateDefault())]
                };

                var importFile = Path.Combine(rootDir, "import-settings.json");
                File.WriteAllText(importFile, JsonSerializer.Serialize(importedSettings, JsonDefaults.Options));

                dialogs.NextOpenFile = importFile;
                dialogs.NextConfirmResult = true;

                var hotkeysRaised = false;
                var layoutRaised = false;
                var sortRaised = false;
                vm.HotkeysChanged += (_, _) => hotkeysRaised = true;
                vm.LayoutChanged += (_, _) => layoutRaised = true;
                vm.SortChanged += (_, _) => sortRaised = true;

                await vm.ImportConfigurationCommand.ExecuteAsync(null);

                // BUG-06: vm.Settings must point directly to host.Settings.Current, not the old detached instance.
                Assert.Same(host.Settings.Current, vm.Settings);
                Assert.False(vm.ShowAlbumPanel);
                Assert.Equal(PlaybackMode.Shuffle, vm.PlayMode);
                Assert.False(vm.IsWaveformMode);
                Assert.Equal((int)ThemeKind.MidnightVinyl, vm.ThemeIndex);
                Assert.Equal(65, Math.Round(vm.SharedVolumeCeiling));
                Assert.Equal(45, Math.Round(vm.ExclusiveVolumeCeiling));
                Assert.Contains(vm.Presets, p => p.Name == "Demo Preset");
                Assert.Equal(host.Settings.Current.ColumnPresets.Count, vm.Presets.Count);
                Assert.Equal(nameof(TrackRowViewModel.Artist), vm.CurrentLayout.SortColumn);
                Assert.True(vm.CurrentLayout.SortDescending);
                Assert.True(hotkeysRaised);
                Assert.True(layoutRaised);
                Assert.True(sortRaised);
            }
            finally
            {
                ThemeManager.Apply(previousTheme);
            }
        });

    // =====================================================================
    // 2. MainViewModel: Deleting active playlist must not overwrite LibraryLayout (BUG-07)
    // =====================================================================

    [Fact]
    public Task MainViewModel_DeleteActivePlaylist_DoesNotOverwriteLibraryLayout() =>
        RunWithHostAsync(async (host, vm, dialogs, _) =>
        {
            vm.LayoutProvider = () => vm.CurrentLayout.Clone();
            host.Settings.Current.LibraryLayout = MakeLayout(nameof(TrackRowViewModel.Album), descending: false, groupCoverSize: 112);

            var playlist = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist A", PlaylistKind.Normal, null);
            var playlistLayout = MakeLayout(nameof(TrackRowViewModel.Title), descending: true, groupCoverSize: 188);
            await host.PlaylistRepository.UpdatePlaylistLayoutAsync(playlist.Id, ViewLayoutFactory.Serialize(playlistLayout));

            await vm.ReloadSourcesPublicAsync();
            var libraryNode = vm.Sources.First(s => s.Kind == SourceKind.Library);
            var playlistNode = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlist.Id);

            await vm.SelectSourceAsync(libraryNode);
            await vm.SelectSourceAsync(playlistNode);
            Assert.Equal(nameof(TrackRowViewModel.Title), vm.CurrentLayout.SortColumn);
            Assert.Equal(188, vm.CurrentLayout.GroupCoverSize);

            dialogs.NextConfirmResult = true;
            await vm.DeletePlaylistFromMenuAsync(playlistNode);

            // LibraryLayout must remain untouched after deleting the active playlist.
            Assert.Equal(nameof(TrackRowViewModel.Album), vm.Settings.LibraryLayout.SortColumn);
            Assert.False(vm.Settings.LibraryLayout.SortDescending);
            Assert.Equal(112, vm.Settings.LibraryLayout.GroupCoverSize);
            Assert.Equal(SourceKind.Library, vm.SelectedSource?.Kind);
            Assert.Equal(nameof(TrackRowViewModel.Album), vm.CurrentLayout.SortColumn);
        });

    // =====================================================================
    // 3. MainViewModel: ApplyTracksAsync uses target layout for background grouping (BUG-27)
    // =====================================================================

    [Fact]
    public Task MainViewModel_ApplyTracks_UsesTargetLayoutGroupingInsteadOfPreviousLayout() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            var tracks = new[]
            {
                MakeTrack(@"D:\DemoMusic\01.flac", "Zebra Track", "Demo Artist", "Demo Album A", "Demo Artist", disc: 1, trackNumber: 2),
                MakeTrack(@"D:\DemoMusic\02.flac", "Middle Track", "Demo Artist", "Demo Album B", "Demo Artist", disc: 1, trackNumber: 1),
                MakeTrack(@"D:\DemoMusic\03.flac", "Alpha Track", "Demo Artist", "Demo Album A", "Demo Artist", disc: 1, trackNumber: 1)
            };
            await host.LibraryRepository.UpsertTracksAsync(tracks);

            host.Settings.Current.LibraryLayout = MakeLayout(
                nameof(TrackRowViewModel.Album),
                descending: false,
                groupSortByDiscTrack: true);

            var flatPlaylist = await host.PlaylistRepository.CreatePlaylistAsync("Demo Flat Playlist", PlaylistKind.Normal, null);
            await host.PlaylistRepository.AddPlaylistItemsAsync(flatPlaylist.Id, tracks);
            var flatLayout = MakeLayout(nameof(TrackRowViewModel.Title), descending: false);
            await host.PlaylistRepository.UpdatePlaylistLayoutAsync(flatPlaylist.Id, ViewLayoutFactory.Serialize(flatLayout));

            await vm.ReloadSourcesPublicAsync();
            var flatNode = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == flatPlaylist.Id);
            var libraryNode = vm.Sources.First(s => s.Kind == SourceKind.Library);

            // Switch to flat-sorted playlist first so IsGroupedViewActive is false.
            await vm.SelectSourceAsync(flatNode);
            Assert.False(vm.IsGroupedViewActive);
            Assert.Equal(["Alpha Track", "Middle Track", "Zebra Track"], vm.Tracks.Select(r => r.Title).ToArray());

            // Switching to grouped Library must pre-sort using Library's Album+Disc/Track order, not Title.
            await vm.SelectSourceAsync(libraryNode);
            Assert.True(vm.IsGroupedViewActive);
            Assert.Equal(["Alpha Track", "Zebra Track", "Middle Track"], vm.Tracks.Select(r => r.Title).ToArray());
        });

    // =====================================================================
    // 4. MainViewModel: ReapplySort no-op when collection order is active (P1 Perf)
    // =====================================================================

    [Fact]
    public Task MainViewModel_ReapplySort_SkipsRedundantViewRefreshWhenSortDescriptionsEmpty() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            await host.LibraryRepository.UpsertTracksAsync(
            [
                MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist", "Demo Album A", "Demo Artist", 1, 2)
            ]);

            await vm.ReloadSourcesPublicAsync();
            await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

            Assert.Empty(vm.TracksView.SortDescriptions);
            Assert.Empty(vm.GroupedTracksView.SortDescriptions);

            var groupedRefreshes = 0;
            var flatRefreshes = 0;
            ((INotifyCollectionChanged)vm.GroupedTracksView).CollectionChanged += (_, _) => groupedRefreshes++;
            ((INotifyCollectionChanged)vm.TracksView).CollectionChanged += (_, _) => flatRefreshes++;

            vm.ReapplySort();

            Assert.Equal(0, groupedRefreshes);
            Assert.Equal(0, flatRefreshes);
        });

    // =====================================================================
    // 5. MainViewModel: ApplyFilter pre-tokenized matching & view count parity (P1 Perf)
    // =====================================================================

    [Fact]
    public Task MainViewModel_ApplyFilter_TokenizedSearchMatchesTrackSearchAndUpdatesVisibleCount() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            await host.LibraryRepository.UpsertTracksAsync(
            [
                MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist A", "Demo Album A", "Demo Artist A", 1, 1),
                MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist B", "Demo Album B", "Demo Artist B", 1, 1),
                MakeTrack(@"D:\DemoMusic\03.flac", "Demo Track 03", "Demo Artist A", "Demo Album B", "Demo Artist A", 1, 2)
            ]);

            await vm.ReloadSourcesPublicAsync();
            await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

            vm.ApplyAdvancedSearch(new SearchQuery("\"Demo Artist A\" \"Album B\"", SearchQuery.InlineFields, SearchFieldMode.Any));
            Assert.True(vm.HasTracks);
            var matched = Assert.Single(vm.TracksView.Cast<TrackRowViewModel>());
            Assert.Equal("Demo Track 03", matched.Title);
            Assert.Contains("1 / 3", vm.PlaylistSubtitle, StringComparison.Ordinal);

            vm.ApplyAdvancedSearch(new SearchQuery("NoSuchTokenXYZ", SearchQuery.InlineFields, SearchFieldMode.Any));
            Assert.False(vm.HasTracks);
            Assert.Empty(vm.TracksView.Cast<TrackRowViewModel>());
            Assert.Contains("没有匹配项", vm.PlaylistSubtitle, StringComparison.Ordinal);

            vm.ClearFilterCommand.Execute(null);
            Assert.True(vm.HasTracks);
            Assert.Equal(3, vm.TracksView.Cast<TrackRowViewModel>().Count());
        });

    // =====================================================================
    // 6. MainViewModel: RefreshCurrentSourceAsync preserves SelectedRows & raises SelectedRowsRestored
    // =====================================================================

    [Fact]
    public Task MainViewModel_RefreshCurrentSource_PreserveSelection_RepopulatesSelectedRowsAndRaisesEvent() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            await host.LibraryRepository.UpsertTracksAsync(
            [
                MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist", "Demo Album A", "Demo Artist", 1, 2),
                MakeTrack(@"D:\DemoMusic\03.flac", "Demo Track 03", "Demo Artist", "Demo Album A", "Demo Artist", 1, 3)
            ]);

            await vm.ReloadSourcesPublicAsync();
            await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

            var oldRow1 = vm.Tracks[0];
            var oldRow3 = vm.Tracks[2];
            oldRow1.IsSelected = true;
            oldRow3.IsSelected = true;
            vm.SelectedRows.Add(oldRow1);
            vm.SelectedRows.Add(oldRow3);
            vm.SelectedRow = oldRow3;

            var restoredCount = 0;
            vm.SelectedRowsRestored += (_, _) => restoredCount++;

            await vm.RefreshCurrentSourceAsync(preserveSelection: true);

            Assert.Equal(1, restoredCount);
            Assert.Equal(2, vm.SelectedRows.Count);
            Assert.DoesNotContain(oldRow1, vm.SelectedRows);
            Assert.DoesNotContain(oldRow3, vm.SelectedRows);
            Assert.All(vm.SelectedRows, row =>
            {
                Assert.Contains(row, vm.Tracks);
                Assert.True(row.IsSelected);
            });
            Assert.NotNull(vm.SelectedRow);
            Assert.NotSame(oldRow3, vm.SelectedRow);
            Assert.Equal(oldRow3.Track.Path, vm.SelectedRow!.Track.Path);
        });

    // =====================================================================
    // 7. MainViewModel: NowPlayingPlaylistRows cleared when leaving page + UntrackVisibleGroupCover
    // =====================================================================

    [Fact]
    public Task MainViewModel_MemoryHygiene_ClearsNowPlayingRowsAndUntracksGroupCovers() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            await host.LibraryRepository.UpsertTracksAsync(
            [
                MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist", "Demo Album B", "Demo Artist", 1, 1)
            ]);

            await vm.ReloadSourcesPublicAsync();
            await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

            Assert.Empty(vm.NowPlayingPlaylistRows);
            vm.IsNowPlayingPageActive = true;
            Assert.Equal(2, vm.NowPlayingPlaylistRows.Count);

            vm.IsNowPlayingPageActive = false;
            Assert.Empty(vm.NowPlayingPlaylistRows);

            var row1 = vm.Tracks[0];
            var row2 = vm.Tracks[1];
            vm.TrackVisibleGroupCover(row1);
            vm.TrackVisibleGroupCover(row2);
            Assert.Equal(2, vm.VisibleGroupCoverCount);

            vm.UntrackVisibleGroupCover(row1);
            Assert.Equal(1, vm.VisibleGroupCoverCount);
            // Idempotent when called twice for the same row.
            vm.UntrackVisibleGroupCover(row1);
            Assert.Equal(1, vm.VisibleGroupCoverCount);

            vm.UntrackVisibleGroupCover(row2);
            Assert.Equal(0, vm.VisibleGroupCoverCount);
        });

    // =====================================================================
    // 8. MainViewModel: Case-insensitive album grouping & active playlist rename title sync (P3)
    // =====================================================================

    [Fact]
    public Task MainViewModel_AlbumGroupingIsCaseInsensitive_AndRenameUpdatesActivePlaylistTitle() =>
        RunWithHostAsync(async (host, vm, dialogs, _) =>
        {
            await host.LibraryRepository.UpsertTracksAsync(
            [
                MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist", "demo album a", "demo artist", 1, 2)
            ]);

            await vm.ReloadSourcesPublicAsync();
            await vm.SelectSourceAsync(vm.Sources.First(s => s.Kind == SourceKind.Library));

            Assert.True(vm.IsGroupedViewActive);
            Assert.Single(vm.GroupedTracksView.Groups);

            var playlist = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist Old", PlaylistKind.Normal, null);
            await vm.ReloadSourcesPublicAsync();
            var playlistNode = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlist.Id);
            await vm.SelectSourceAsync(playlistNode);
            Assert.Equal("Demo Playlist Old", vm.PlaylistTitle);

            dialogs.NextAskTextResult = "Demo Playlist Renamed";
            await vm.RenamePlaylistFromMenuAsync(playlistNode);

            Assert.Equal("Demo Playlist Renamed", vm.PlaylistTitle);
        });

    // =====================================================================
    // 9. MainViewModel: Dispose is idempotent and guards post-dispose calls (BUG-28)
    // =====================================================================

    [Fact]
    public Task MainViewModel_Dispose_IsIdempotentAndSafeAgainstPostDisposeStatusUpdates() =>
        RunWithHostAsync(async (_, vm, _, _) =>
        {
            vm.SetStatus("Demo Status");
            vm.FilterText = "Demo";
            vm.StartWaveformLoad(@"D:\DemoMusic\nonexistent.flac");

            vm.Dispose();
            vm.Dispose();

            // Must not throw or restart timers after disposal.
            vm.SetStatus("Ignored After Dispose");
            await Task.CompletedTask;
        });

    // =====================================================================
    // 10. Shuffle: BuildNextShuffleRound keeps all N tracks & avoids immediate repeat (P2)
    // =====================================================================

    [Fact]
    public void BuildNextShuffleRound_PreservesAllPlayableTracksAndAvoidsBackToBackRepeat()
    {
        var playable = Enumerable.Range(1, 5)
            .Select(i => new TrackRowViewModel(
                MakeTrack($@"D:\DemoMusic\{i:00}.flac", $"Demo Track {i:00}", "Demo Artist", "Demo Album A", "Demo Artist", 1, i),
                i))
            .ToList();

        var lastPlayed = playable[2];
        for (var seed = 0; seed < 50; seed++)
        {
            var nextRound = MainViewModel.BuildNextShuffleRound(playable, lastPlayed, new Random(seed));

            Assert.Equal(playable.Count, nextRound.Count);
            Assert.NotSame(lastPlayed, nextRound[0]);
            Assert.Equal(
                playable.Select(r => r.Track.Path).OrderBy(p => p),
                nextRound.Select(r => r.Track.Path).OrderBy(p => p));
        }

        // Single-track list remains intact without out-of-range swaps.
        var single = MainViewModel.BuildNextShuffleRound([playable[0]], playable[0], new Random(1));
        Assert.Single(single);
        Assert.Same(playable[0], single[0]);
    }

    // =====================================================================
    // 10b. MainViewModel: Real WPF-bound DataGrid/ListView selection clear outside DeferRefresh
    // =====================================================================

    [Fact]
    public Task MainViewModel_WpfBoundSelectors_RemoveSelectedRefreshAndSwitchSource_DoNotThrowDuringDeferRefresh() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            var tracksA = new[]
            {
                MakeTrack(@"D:\DemoMusic\a01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\a02.flac", "Demo Track 02", "Demo Artist", "Demo Album A", "Demo Artist", 1, 2),
                MakeTrack(@"D:\DemoMusic\a03.flac", "Demo Track 03", "Demo Artist", "Demo Album A", "Demo Artist", 1, 3)
            };
            var tracksB = new[]
            {
                MakeTrack(@"D:\DemoMusic\b01.flac", "Demo Track B01", "Demo Artist", "Demo Album B", "Demo Artist", 1, 1),
                MakeTrack(@"D:\DemoMusic\b02.flac", "Demo Track B02", "Demo Artist", "Demo Album B", "Demo Artist", 1, 2)
            };
            await host.LibraryRepository.UpsertTracksAsync(tracksA.Concat(tracksB).ToArray());

            var playlistA = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist A", PlaylistKind.Normal, null);
            var playlistB = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist B", PlaylistKind.Normal, null);
            await host.PlaylistRepository.AddPlaylistItemsAsync(playlistA.Id, tracksA);
            await host.PlaylistRepository.AddPlaylistItemsAsync(playlistB.Id, tracksB);

            // Wire real WPF DataGrid & ListView with the same TwoWay SelectedItem bindings as MainWindow.xaml.
            var trackGrid = new DataGrid { DataContext = vm, SelectionMode = DataGridSelectionMode.Extended };
            BindingOperations.SetBinding(trackGrid, ItemsControl.ItemsSourceProperty, new Binding(nameof(MainViewModel.TracksView)));
            BindingOperations.SetBinding(trackGrid, Selector.SelectedItemProperty,
                new Binding(nameof(MainViewModel.SelectedRow)) { Mode = BindingMode.TwoWay });
            trackGrid.SelectionChanged += (_, e) =>
            {
                foreach (var removed in e.RemovedItems.OfType<TrackRowViewModel>())
                {
                    removed.IsSelected = false;
                }

                vm.SelectedRows.Clear();
                foreach (var selected in trackGrid.SelectedItems.OfType<TrackRowViewModel>())
                {
                    selected.IsSelected = true;
                    vm.SelectedRows.Add(selected);
                }
            };

            var groupedList = new ListView { DataContext = vm, SelectionMode = SelectionMode.Extended };
            BindingOperations.SetBinding(groupedList, ItemsControl.ItemsSourceProperty, new Binding(nameof(MainViewModel.GroupedTracksView)));
            BindingOperations.SetBinding(groupedList, Selector.SelectedItemProperty,
                new Binding(nameof(MainViewModel.SelectedRow)) { Mode = BindingMode.TwoWay });
            groupedList.SelectionChanged += (_, e) =>
            {
                foreach (var removed in e.RemovedItems.OfType<TrackRowViewModel>())
                {
                    removed.IsSelected = false;
                }

                vm.SelectedRows.Clear();
                foreach (var selected in groupedList.SelectedItems.OfType<TrackRowViewModel>())
                {
                    selected.IsSelected = true;
                    vm.SelectedRows.Add(selected);
                }
            };

            await vm.ReloadSourcesPublicAsync();
            var nodeA = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistA.Id);
            var nodeB = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistB.Id);
            await vm.SelectSourceAsync(nodeA);
            Assert.Equal(3, vm.Tracks.Count);

            // Prove the harness exercises WPF's Selector.SetCurrentToSelected() -> VerifyRefreshNotDeferred() guard.
            groupedList.SelectedItem = vm.Tracks[0];
            Assert.Same(vm.Tracks[0], vm.SelectedRow);
            Assert.Throws<InvalidOperationException>(() =>
            {
                using (vm.TracksView.DeferRefresh())
                {
                    vm.SelectedRow = null;
                }
            });

            // 1) RemoveSelectedAsync while a track is selected must update UI immediately without throwing.
            var toRemove = vm.Tracks[1];
            groupedList.SelectedItem = toRemove;
            Assert.Same(toRemove, vm.SelectedRow);
            Assert.Contains(toRemove, vm.SelectedRows);

            await vm.RemoveSelectedCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Tracks.Count);
            Assert.DoesNotContain(vm.Tracks, r => r.Track.Path == toRemove.Track.Path);
            Assert.Null(vm.SelectedRow);
            Assert.Empty(vm.SelectedRows);
            Assert.DoesNotContain("失败", vm.StatusMessage, StringComparison.Ordinal);
            Assert.Equal(2, vm.Sources.First(s => s.Playlist?.Id == playlistA.Id).Count);

            // 2) RefreshCurrentSourceAsync(preserveSelection: true) (e.g. file watcher) while a row is selected.
            var keepSelectedPath = vm.Tracks[0].Track.Path;
            groupedList.SelectedItem = vm.Tracks[0];
            Assert.NotNull(vm.SelectedRow);

            await vm.RefreshCurrentSourceAsync(preserveSelection: true);
            Assert.Equal(2, vm.Tracks.Count);
            Assert.NotNull(vm.SelectedRow);
            Assert.Equal(keepSelectedPath, vm.SelectedRow!.Track.Path);
            Assert.Single(vm.SelectedRows);

            // 3) SelectSourceAsync while a row is selected must switch cleanly without DeferRefresh exception.
            nodeB = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistB.Id);
            await vm.SelectSourceAsync(nodeB);
            Assert.Equal("Demo Playlist B", vm.PlaylistTitle);
            Assert.Equal(2, vm.Tracks.Count);
            Assert.Equal(playlistB.Id, vm.SelectedSource?.Playlist?.Id);
            Assert.Null(vm.SelectedRow);
            Assert.Empty(vm.SelectedRows);
            Assert.DoesNotContain("加载失败", vm.StatusMessage, StringComparison.Ordinal);

            // Select a row in playlist B and switch back to playlist A.
            groupedList.SelectedItem = vm.Tracks[1];
            Assert.NotNull(vm.SelectedRow);
            nodeA = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistA.Id);
            await vm.SelectSourceAsync(nodeA);
            Assert.Equal("Demo Playlist A", vm.PlaylistTitle);
            Assert.Equal(2, vm.Tracks.Count);
            Assert.Equal(playlistA.Id, vm.SelectedSource?.Playlist?.Id);
            Assert.Null(vm.SelectedRow);
        });

    [Fact]
    public Task MainViewModel_SelectSource_WhenLoadFails_RollsBackSelectedSourceToActiveSource() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            var tracksA = new[]
            {
                MakeTrack(@"D:\DemoMusic\a01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1)
            };
            await host.LibraryRepository.UpsertTracksAsync(tracksA);

            var playlistA = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist A", PlaylistKind.Normal, null);
            var playlistB = await host.PlaylistRepository.CreatePlaylistAsync("Demo Playlist B", PlaylistKind.Normal, null);
            await host.PlaylistRepository.AddPlaylistItemsAsync(playlistA.Id, tracksA);

            await vm.ReloadSourcesPublicAsync();
            var nodeA = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistA.Id);
            var nodeB = vm.Sources.First(s => s.Kind == SourceKind.Playlist && s.Playlist?.Id == playlistB.Id);

            await vm.SelectSourceAsync(nodeA);
            Assert.Equal(playlistA.Id, vm.SelectedSource?.Playlist?.Id);
            Assert.Equal("Demo Playlist A", vm.PlaylistTitle);

            // Simulate a failure during source switch after sidebar selection already moved to nodeB.
            vm.LayoutProvider = () => throw new InvalidOperationException("Simulated capture failure");
            await vm.SelectSourceAsync(nodeB);

            // Sidebar selection must roll back to the still-displayed active source (Demo Playlist A).
            Assert.Equal(playlistA.Id, vm.SelectedSource?.Playlist?.Id);
            Assert.Equal("Demo Playlist A", vm.PlaylistTitle);
            Assert.Single(vm.Tracks);
            Assert.Contains("加载失败", vm.StatusMessage, StringComparison.Ordinal);
        });

    // =====================================================================
    // 11. WebTagSearchViewModel: BuildMatches filters out missing/unwritable files (P2)
    // =====================================================================

    [Fact]
    public Task WebTagSearchViewModel_BuildMatchesAndWrite_ExcludeMissingFiles() =>
        RunOnStaDispatcherAsync(async () =>
        {
            var writableTrack = MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1);
            var missingTrack = MakeTrack(@"D:\DemoMusic\02.flac", "Demo Track 02", "Demo Artist", "Demo Album A", "Demo Artist", 1, 2);
            missingTrack.IsMissing = true;

            var release = CreateDemoRelease(artworkUrl: null);
            var webTags = new FakeWebTagService(
                searchHandler: (_, _, _) => Task.FromResult<IReadOnlyList<WebTagSearchItem>>([CreateDemoSearchItem(artworkUrl: null)]),
                releaseHandler: (_, _, _) => Task.FromResult(release),
                coverHandler: (_, _) => Task.FromResult(new WebTagCover([], "image/png")));

            var vm = new WebTagSearchViewModel(
                [writableTrack, missingTrack],
                webTags,
                new InMemorySettingsService(),
                new NullAppLogger());

            await vm.SearchCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Step);

            await vm.GoToMatchCommand.ExecuteAsync(null);
            Assert.Equal(3, vm.Step);
            Assert.Equal(2, vm.LocalFiles.Count);

            var matches = vm.BuildMatches();
            var singleMatch = Assert.Single(matches);
            Assert.Same(writableTrack, singleMatch.LocalTrack);

            WebTagApplyPlan? appliedPlan = null;
            vm.ApplyRequested += (_, e) => appliedPlan = e.Plan;

            await vm.WriteCommand.ExecuteAsync(null);

            Assert.NotNull(appliedPlan);
            var singleEdit = Assert.Single(appliedPlan!.Edits);
            Assert.Same(writableTrack, singleEdit.Track);
            vm.Shutdown();
        });

    // =====================================================================
    // 12. WebTagSearchViewModel: AlbumGroup / Source switch cancels in-flight ops & suppresses stale errors
    // =====================================================================

    [Fact]
    public Task WebTagSearchViewModel_SwitchAlbumGroupOrSource_ClearsReleaseAndSuppressesStaleErrors() =>
        RunOnStaDispatcherAsync(async () =>
        {
            var trackA = MakeTrack(@"D:\DemoMusic\A\01.flac", "Demo Track 01", "Demo Artist A", "Demo Album A", "Demo Artist A", 1, 1);
            var trackB = MakeTrack(@"D:\DemoMusic\B\01.flac", "Demo Track 01", "Demo Artist B", "Demo Album B", "Demo Artist B", 1, 1);

            var pngBytes = CreateOnePixelPng();
            var staleGate = new TaskCompletionSource<IReadOnlyList<WebTagSearchItem>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstCall = true;

            var webTags = new FakeWebTagService(
                searchHandler: async (_, _, _) =>
                {
                    if (firstCall)
                    {
                        firstCall = false;
                        return await staleGate.Task;
                    }

                    return [CreateDemoSearchItem(artworkUrl: "https://example.invalid/cover.png")];
                },
                releaseHandler: (_, _, _) => Task.FromResult(CreateDemoRelease(artworkUrl: "https://example.invalid/cover.png")),
                coverHandler: (_, _) => Task.FromResult(new WebTagCover(pngBytes, "image/png")));

            var vm = new WebTagSearchViewModel(
                [trackA, trackB],
                webTags,
                new InMemorySettingsService(),
                new NullAppLogger());

            var messages = new List<string>();
            vm.MessageRequested += (_, e) => messages.Add(e.Message);

            // Start search on Group A, switch to Group B while in-flight, then fault the stale call.
            var searchTask = vm.SearchCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.AlbumGroups.Count);
            vm.SelectedAlbumGroup = vm.AlbumGroups[1];
            staleGate.SetException(new InvalidOperationException("Simulated late network failure after cancel"));
            await searchTask;

            // Stale exception after cancellation/switch must NOT surface a popup error.
            Assert.Empty(messages);

            // Now load a real release + cover, wait for cover ready, then switch group and verify reset.
            await vm.SearchCommand.ExecuteAsync(null);
            await vm.GoToMatchCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => !vm.IsCoverLoading && vm.CoverImage is not null, TimeSpan.FromSeconds(5));
            Assert.Contains("PNG 1×1", vm.CoverStatus, StringComparison.Ordinal);

            vm.SelectedAlbumGroup = vm.AlbumGroups[0];
            Assert.Null(vm.CoverImage);
            Assert.Empty(vm.RemoteTracks);
            Assert.Empty(vm.LocalFiles);
            Assert.Equal("未加载", vm.CoverStatus);
            vm.Shutdown();
        });

    // =====================================================================
    // 13. WebTagSearchViewModel: Parallel bounded thumbnail downloads + off-UI decode
    // =====================================================================

    [Fact]
    public Task WebTagSearchViewModel_LoadThumbnails_RunsWithBoundedParallelismAndFreezesImages() =>
        RunOnStaDispatcherAsync(async () =>
        {
            var pngBytes = CreateOnePixelPng();
            var items = Enumerable.Range(1, 6)
                .Select(i => CreateDemoSearchItem($"rel-{i}", $"https://example.invalid/thumb-{i}.png"))
                .ToList();

            var inFlight = 0;
            var peakInFlight = 0;
            var twoConcurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var webTags = new FakeWebTagService(
                searchHandler: (_, _, _) => Task.FromResult<IReadOnlyList<WebTagSearchItem>>(items),
                releaseHandler: (_, _, _) => Task.FromResult(CreateDemoRelease(artworkUrl: null)),
                coverHandler: async (_, token) =>
                {
                    var current = Interlocked.Increment(ref inFlight);
                    int snapshot;
                    while (current > (snapshot = Volatile.Read(ref peakInFlight)))
                    {
                        Interlocked.CompareExchange(ref peakInFlight, current, snapshot);
                    }

                    if (current >= 2)
                    {
                        twoConcurrent.TrySetResult();
                    }

                    try
                    {
                        await Task.WhenAny(twoConcurrent.Task, Task.Delay(1000, token));
                        token.ThrowIfCancellationRequested();
                        return new WebTagCover(pngBytes, "image/png");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlight);
                    }
                });

            var track = MakeTrack(@"D:\DemoMusic\01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1);
            var vm = new WebTagSearchViewModel([track], webTags, new InMemorySettingsService(), new NullAppLogger());

            await vm.SearchCommand.ExecuteAsync(null);
            await WaitUntilAsync(() => vm.Results.All(r => r.Thumbnail is not null), TimeSpan.FromSeconds(5));

            Assert.All(vm.Results, row =>
            {
                Assert.NotNull(row.Thumbnail);
                Assert.True(row.Thumbnail!.IsFrozen);
            });
            Assert.InRange(peakInFlight, 2, 4);
            vm.Shutdown();
        });

    // =====================================================================
    // 14. MainViewModel: Chord engine "not installed" banner must not flash before probe/cache check
    // =====================================================================

    [Fact]
    public Task MainViewModel_ChordNotInstalledPrompt_DoesNotFlashBeforeStatusCheckedOrDuringCacheCheck() =>
        RunWithHostAsync(async (host, vm, _, _) =>
        {
            host.Settings.Current.Visualization.NowPlayingKind = NowPlayingVisualizerKind.Chords;
            vm.RefreshVisualizer();

            var track = MakeTrack(@"D:\DemoMusic\DemoTrack01.flac", "Demo Track 01", "Demo Artist", "Demo Album A", "Demo Artist", 1, 1);
            vm.CurrentRow = new TrackRowViewModel(track, 1);

            // 初始化阶段尚未探测引擎状态前：即使 HasCurrentTrack=true 且 _isChordEngineInstalled 仍为默认值 false，
            // 也绝对不能误报“尚未安装”。
            Assert.False(vm.IsChordEngineStatusChecked);
            Assert.False(vm.ShowChordNotInstalledState);
            Assert.False(vm.ShowChordIdleEmptyState);

            // 切到正在播放页并触发刷新后，同步阶段立刻进入 IsCheckingChordCache，
            // 直到后台真实核查完引擎状态且确认未安装时才呈现未安装提示。
            vm.IsNowPlayingPageActive = true;
            Assert.False(vm.ShowChordNotInstalledState);

            await WaitUntilAsync(() => vm.IsChordEngineStatusChecked && !vm.IsCheckingChordCache, TimeSpan.FromSeconds(5));
            Assert.Equal(!vm.IsChordEngineInstalled, vm.ShowChordNotInstalledState);
        });

    // =====================================================================
    // Helpers
    // =====================================================================

    private static Task RunWithHostAsync(Func<AppHost, MainViewModel, StubDialogService, string, Task> body) =>
        RunOnStaDispatcherAsync(async () =>
        {
            var rootDir = Path.Combine(Path.GetTempPath(), "EchoGarage.Tests", "vm-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rootDir);
            var host = new AppHost(new AppPaths(rootDir));
            MainViewModel? vm = null;
            try
            {
                await host.InitializeAsync();
                var dialogs = new StubDialogService();
                vm = new MainViewModel(host, dialogs, waveformModeDiagnostics: false, restoreSessionOnStartup: false);
                await body(host, vm, dialogs, rootDir);
            }
            finally
            {
                vm?.Dispose();
                host.Shutdown();
                SqliteConnection.ClearAllPools();
                TryDeleteDirectory(rootDir);
            }
        });

    private static Task RunOnStaDispatcherAsync(Func<Task> action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            Exception? failure = null;

            async void Run()
            {
                try
                {
                    await action();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
                finally
                {
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            }

            dispatcher.BeginInvoke(new Action(Run), DispatcherPriority.Normal);
            Dispatcher.Run();

            if (failure is not null)
            {
                tcs.SetException(failure);
            }
            else
            {
                tcs.SetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(15);
        }

        Assert.True(predicate(), "Condition was not satisfied before timeout.");
    }

    private static PlaylistViewLayout MakeLayout(
        string sortColumn,
        bool descending = false,
        double groupCoverSize = PlaylistViewLayout.DefaultGroupCoverSize,
        bool groupSortByDiscTrack = true)
    {
        var layout = ViewLayoutFactory.CreateDefault();
        layout.SortColumn = sortColumn;
        layout.SortDescending = descending;
        layout.GroupCoverSize = groupCoverSize;
        layout.GroupSortByDiscTrack = groupSortByDiscTrack;
        return ViewLayoutFactory.Normalize(layout);
    }

    private static Track MakeTrack(
        string path,
        string title,
        string artist,
        string album,
        string albumArtist,
        int disc,
        int trackNumber) => new()
    {
        Path = path,
        IsInLibrary = true,
        Title = title,
        Artist = artist,
        Album = album,
        AlbumArtist = albumArtist,
        DiscNumber = disc,
        TrackNumber = trackNumber,
        DurationMs = 180_000,
        FileSize = 4_096_000,
        ModifiedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Codec = "FLAC"
    };

    private static WebTagSearchItem CreateDemoSearchItem(string releaseId = "rel-01", string? artworkUrl = null) => new()
    {
        SourceId = WebTagSourceIds.AppleMusicJp,
        ReleaseId = releaseId,
        Title = "Demo Album A",
        Artist = "Demo Artist",
        TrackCount = 2,
        Year = 2025,
        ArtworkUrl = artworkUrl
    };

    private static WebTagRelease CreateDemoRelease(string? artworkUrl) => new()
    {
        SourceId = WebTagSourceIds.AppleMusicJp,
        ReleaseId = "rel-01",
        Title = "Demo Album A",
        Artist = "Demo Artist",
        ArtworkUrl = artworkUrl,
        AlbumFields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [WebTagFieldKeys.Album] = "Demo Album A",
            [WebTagFieldKeys.AlbumArtist] = "Demo Artist",
            [WebTagFieldKeys.Year] = "2025"
        },
        Tracks =
        [
            new WebTagTrack
            {
                DiscNumber = 1,
                TrackNumber = 1,
                DurationMs = 180_000,
                Fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [WebTagFieldKeys.Title] = "Demo Track 01 (Web)",
                    [WebTagFieldKeys.Artist] = "Demo Artist",
                    [WebTagFieldKeys.Track] = "1",
                    [WebTagFieldKeys.Disc] = "1"
                }
            },
            new WebTagTrack
            {
                DiscNumber = 1,
                TrackNumber = 2,
                DurationMs = 180_000,
                Fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [WebTagFieldKeys.Title] = "Demo Track 02 (Web)",
                    [WebTagFieldKeys.Artist] = "Demo Artist",
                    [WebTagFieldKeys.Track] = "2",
                    [WebTagFieldKeys.Disc] = "1"
                }
            }
        ]
    };

    private static byte[] CreateOnePixelPng()
    {
        var bitmap = BitmapSource.Create(
            1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[] { 32, 128, 224, 255 }, 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore transient test cleanup file locks.
        }
    }

    private sealed class StubDialogService : IDialogService
    {
        public string? NextOpenFile { get; set; }
        public string? NextAskTextResult { get; set; }
        public bool NextConfirmResult { get; set; } = true;

        public ColumnsEditResult? EditColumns(PlaylistViewLayout layout, IReadOnlyList<ColumnPreset> presets) => null;
        public ConversionSettingsResult? EditConversionSettings(IReadOnlyList<ConversionPreset> presets) => null;
        public SmartPlaylistDefinition? EditSmartPlaylist(string playlistName, SmartPlaylistDefinition definition) => null;
        public TagBatchEdit? EditTags(IReadOnlyList<Track> tracks, IReadOnlyList<AudioTagData> currentTags) => null;
        public WebTagApplyPlan? SearchWebTags(IReadOnlyList<Track> tracks) => null;
        public SearchQuery? ShowAdvancedSearch(SearchQuery? current) => null;
        public string? AskText(string title, string prompt, string initialValue) => NextAskTextResult;
        public long? PickPlaylist(IReadOnlyList<Playlist> candidates, string title) => null;
        public string? PickFolder(string title, string? initialDirectory = null) => null;
        public IReadOnlyList<string> PickAudioFiles() => [];
        public string? PickImageFile() => null;
        public string? PickSaveFile(string filter, string defaultFileName) => null;
        public string? PickOpenFile(string filter) => NextOpenFile;
        public void ShowFileAssociations(AppHost host) { }
        public bool Confirm(string message, string title = "确认") => NextConfirmResult;
        public void Info(string message, string title = "提示") { }
        public void Error(string message, string title = "错误") { }
        public ConversionConflictChoice ShowConversionConflict(int conflictCount) => ConversionConflictChoice.Cancel;
        public ConversionResampleChoice ShowConversionResamplePrompt(ConversionResamplePrompt prompt) => ConversionResampleChoice.Cancel;
        public ConversionResampleScopeChoice ShowConversionResampleScopePrompt(ConversionResampleScopePrompt prompt) => ConversionResampleScopeChoice.Cancel;
    }

    private sealed class FakeWebTagSource(string id, string displayName) : IWebTagSource
    {
        public string Id { get; } = id;
        public string DisplayName { get; } = displayName;
        public WebTagSourceCapabilities Capabilities { get; } = new();
        public Task<IReadOnlyList<WebTagSearchItem>> SearchAsync(WebTagSearchQuery query, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<WebTagSearchItem>>([]);
        public Task<WebTagRelease> GetReleaseAsync(string releaseId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public bool TryParseReleaseId(string input, out string releaseId)
        {
            releaseId = string.Empty;
            return false;
        }
        public Task TestConnectionAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeWebTagService(
        Func<string, string, CancellationToken, Task<IReadOnlyList<WebTagSearchItem>>> searchHandler,
        Func<string, string, CancellationToken, Task<WebTagRelease>> releaseHandler,
        Func<string, CancellationToken, Task<WebTagCover>> coverHandler) : IWebTagService
    {
        private readonly IReadOnlyList<IWebTagSource> _sources =
        [
            new FakeWebTagSource(WebTagSourceIds.AppleMusicJp, "Demo Source")
        ];

        public IReadOnlyList<IWebTagSource> Sources => _sources;
        public IReadOnlyList<IWebTagSource> EnabledSources => _sources;
        public string DefaultSourceId => WebTagSourceIds.AppleMusicJp;

        public IWebTagSource? FindSource(string? sourceId) =>
            _sources.FirstOrDefault(s => string.Equals(s.Id, sourceId, StringComparison.OrdinalIgnoreCase));

        public Task<IReadOnlyList<WebTagSearchItem>> SearchAsync(string sourceId, string term, CancellationToken cancellationToken) =>
            searchHandler(sourceId, term, cancellationToken);

        public Task<WebTagRelease> GetReleaseAsync(string sourceId, string releaseId, CancellationToken cancellationToken) =>
            releaseHandler(sourceId, releaseId, cancellationToken);

        public Task<WebTagCover> DownloadCoverAsync(string artworkUrl, CancellationToken cancellationToken) =>
            coverHandler(artworkUrl, cancellationToken);

        public bool TryParseReleaseId(string sourceId, string input, out string releaseId)
        {
            releaseId = string.Empty;
            return false;
        }

        public Task<WebTagConnectionTestResult> TestConnectionAsync(string sourceId, CancellationToken cancellationToken) =>
            Task.FromResult(WebTagConnectionTestResult.Ok(TimeSpan.Zero));
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        public AppSettings Current { get; } = new();
        public event EventHandler<AppSettings>? Changed
        {
            add { }
            remove { }
        }
        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SaveAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ImportAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NullAppLogger : IAppLogger
    {
        public string LogDirectory => string.Empty;
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public void Debug(string message) { }
    }
}
