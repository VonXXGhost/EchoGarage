using System.Diagnostics;
using System.IO.Compression;
using EchoGarage.Core.Abstractions;
using EchoGarage.Core.Models;
using EchoGarage.Core.Services;
using EchoGarage.Infrastructure.Chords;
using EchoGarage.Infrastructure.Configuration;
using EchoGarage.Infrastructure.Data;
using EchoGarage.Infrastructure.Logging;
using Microsoft.Data.Sqlite;

namespace EchoGarage.Tests;

public sealed class ChordInfrastructureTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private readonly AppPaths _paths;
    private readonly FileLogger _logger;
    private readonly SqliteDatabase _database;
    private readonly SqliteLibraryRepository _library;
    private readonly SqliteChordCache _chordCache;

    public ChordInfrastructureTests()
    {
        _paths = new AppPaths(_workspace.Combine("state"));
        _paths.EnsureCreated();
        _logger = new FileLogger(_paths);
        _database = new SqliteDatabase(_paths, _logger);
        _library = new SqliteLibraryRepository(_database, _logger);
        _chordCache = new SqliteChordCache(_database, _logger);
        _library.InitializeAsync().GetAwaiter().GetResult();
    }

    // =====================================================================
    // SQLite Schema v8 -> v9 Migration & SqliteChordCache
    // =====================================================================

    [Fact]
    public async Task Database_MigratesVersion8ToVersion9_CreatesChordCacheTableAndPreservesTracks()
    {
        var paths = new AppPaths(_workspace.Combine("migrate-v8"));
        paths.EnsureCreated();
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        await using (var conn = new SqliteConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE tracks (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Path TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    FolderId INTEGER NULL,
                    IsInLibrary INTEGER NOT NULL DEFAULT 1,
                    IsMissing INTEGER NOT NULL DEFAULT 0,
                    Title TEXT NOT NULL DEFAULT '',
                    DurationMs INTEGER NOT NULL DEFAULT 0);
                INSERT INTO tracks (Path, Title, DurationMs)
                VALUES ('demo/track01.flac', 'Demo Track 01', 210000);
                PRAGMA user_version = 8;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var db = new SqliteDatabase(paths, new FileLogger(paths));
        await db.InitializeAsync();

        await using var check = new SqliteConnection(connStr);
        await check.OpenAsync();

        await using (var verCmd = check.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(10L, Convert.ToInt64(await verCmd.ExecuteScalarAsync()));
        }

        await using (var tblCmd = check.CreateCommand())
        {
            tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name='track_chord_cache';";
            Assert.Equal("track_chord_cache", await tblCmd.ExecuteScalarAsync());
        }

        await using (var colCmd = check.CreateCommand())
        {
            colCmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('track_chord_cache') WHERE name='SectionsJson';";
            Assert.Equal(1L, Convert.ToInt64(await colCmd.ExecuteScalarAsync()));
        }

        await using (var trackCmd = check.CreateCommand())
        {
            trackCmd.CommandText = "SELECT Title FROM tracks WHERE Path='demo/track01.flac';";
            Assert.Equal("Demo Track 01", await trackCmd.ExecuteScalarAsync());
        }
    }

    [Fact]
    public async Task Database_MigratesVersion9ToVersion10_AddsSectionsColumnAndPreservesManualKey()
    {
        var paths = new AppPaths(_workspace.Combine("migrate-v9"));
        paths.EnsureCreated();
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = paths.DatabaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        var samplePath = PathUtil.Normalize(_workspace.Combine("Demo Album A", "Demo Track 01.flac"));
        await using (var conn = new SqliteConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE track_chord_cache (
                    Path              TEXT PRIMARY KEY COLLATE NOCASE,
                    FileSize          INTEGER NOT NULL DEFAULT 0,
                    ModifiedAtUtc     TEXT NOT NULL,
                    DurationMs        INTEGER NOT NULL DEFAULT 0,
                    EngineId          TEXT NOT NULL DEFAULT '',
                    EngineVersion     INTEGER NOT NULL DEFAULT 0,
                    ChordsJson        TEXT NULL,
                    KeySegmentsJson   TEXT NULL,
                    DownbeatsJson     TEXT NULL,
                    ManualKeyOverride TEXT NULL,
                    UpdatedAtUtc      TEXT NOT NULL
                );
                INSERT INTO track_chord_cache
                    (Path, FileSize, ModifiedAtUtc, DurationMs, EngineId, EngineVersion, ChordsJson, KeySegmentsJson, ManualKeyOverride, UpdatedAtUtc)
                VALUES
                    (@p, 1000, '2026-12-19T00:00:00Z', 180000, 'sheetsage2-bf16', 1, '[]', '[]', 'D:major', '2026-12-19T00:00:00Z');
                PRAGMA user_version = 9;
                """;
            cmd.Parameters.AddWithValue("@p", samplePath);
            await cmd.ExecuteNonQueryAsync();
        }

        var db = new SqliteDatabase(paths, new FileLogger(paths));
        await db.InitializeAsync();
        var cache = new SqliteChordCache(db, new FileLogger(paths));

        var loaded = await cache.TryGetAsync(samplePath);
        Assert.NotNull(loaded);
        Assert.Equal("D:major", loaded.ManualKeyOverride);
        Assert.Empty(loaded.Sections);
    }

    [Fact]
    public async Task SqliteChordCache_RoundTripClearAndMoveSync_PreservesManualKeyOverride()
    {
        var p1 = _workspace.Combine("Demo Album A", "Demo Track 01.flac");
        var p2 = _workspace.Combine("Demo Album A", "Demo Track 02.flac");
        var p1Moved = _workspace.Combine("Demo Album A", "Demo Track 01 Renamed.flac");

        await _chordCache.SaveAnalysisAsync(new ChordCacheEntry
        {
            Path = p1,
            FileSize = 10_000_000,
            ModifiedAtUtc = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc),
            DurationMs = 240_000,
            EngineId = "sheetsage2-bf16",
            EngineVersion = 2,
            Chords = [new(0, 2000, "F:maj7"), new(2000, 4000, "G:maj/3")],
            KeySegments = [new(0, 240_000, "A:minor")],
            Downbeats = [new(0, 4, 4), new(2000, 4, 4)],
            Sections = [new(0, 2000, "intro"), new(2000, 4000, "verse")],
            ManualKeyOverride = "Eb:major",
            UpdatedAtUtc = DateTime.UtcNow
        });

        await _chordCache.SaveAnalysisAsync(new ChordCacheEntry
        {
            Path = p2,
            FileSize = 8_000_000,
            ModifiedAtUtc = new DateTime(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc),
            DurationMs = 180_000,
            EngineId = "sheetsage2-bf16",
            EngineVersion = 2,
            Chords = [new(0, 2000, "C:maj")],
            KeySegments = [new(0, 180_000, "C:major")],
            Downbeats = [],
            UpdatedAtUtc = DateTime.UtcNow
        });

        var loaded = await _chordCache.TryGetAsync(p1);
        Assert.NotNull(loaded);
        Assert.Equal(2, loaded.Chords.Count);
        Assert.Equal("G:maj/3", loaded.Chords[1].Symbol);
        Assert.Single(loaded.KeySegments);
        Assert.Equal(2, loaded.Downbeats.Count);
        Assert.Equal(2, loaded.Sections.Count);
        Assert.Equal("verse", loaded.Sections[1].Label);
        Assert.Equal("Eb:major", loaded.ManualKeyOverride);

        var statsBefore = await _chordCache.GetStatsAsync();
        Assert.Equal(2, statsBefore.TotalCount);
        Assert.Equal(2, statsBefore.AnalyzedCount);
        Assert.Equal(1, statsBefore.ManualKeyCount);

        // 清空分析缓存：无手动调性的 p2 被删除；含手动调性的 p1 清空分析列但完整保留 ManualKeyOverride！
        var cleared = await _chordCache.ClearAnalysisAsync();
        Assert.Equal(2, cleared);
        Assert.Null(await _chordCache.TryGetAsync(p2));

        var p1AfterClear = await _chordCache.TryGetAsync(p1);
        Assert.NotNull(p1AfterClear);
        Assert.Empty(p1AfterClear.Chords);
        Assert.Empty(p1AfterClear.Sections);
        Assert.Equal("Eb:major", p1AfterClear.ManualKeyOverride);

        // 文件移动同步迁移路径
        await _chordCache.MovePathAsync(p1, p1Moved);
        Assert.Null(await _chordCache.TryGetAsync(p1));
        var moved = await _chordCache.TryGetAsync(p1Moved);
        Assert.NotNull(moved);
        Assert.Equal("Eb:major", moved.ManualKeyOverride);

        // 删除同步清理
        await _chordCache.DeletePathsAsync([p1Moved]);
        Assert.Null(await _chordCache.TryGetAsync(p1Moved));
    }

    // =====================================================================
    // ChordService: cache hit, duration-tolerant invalidation, manual key
    // =====================================================================

    [Fact]
    public async Task ChordService_DurationTolerantInvalidationAndManualKeyOverride()
    {
        var fakeAnalyzer = new FakeChordAnalyzer();
        using var service = new ChordService(fakeAnalyzer, _chordCache, _logger);

        var trackPath = _workspace.Combine("Demo Track 01.wav");
        File.WriteAllBytes(trackPath, new byte[256]);
        var t1 = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

        // 首次分析落盘
        var first = await service.AnalyzeAsync(trackPath, knownFileSize: 1000, knownModifiedAtUtc: t1, knownDurationMs: 200_000);
        Assert.True(first.HasAnalysis);
        Assert.False(first.IsFromCache);
        Assert.Equal(1, fakeAnalyzer.Calls);

        // 仅修改封面/标签（FileSize 与 ModifiedAtUtc 变动，但 DurationMs 差 <= 1000 ms）-> 命中缓存，不重算！
        var cachedAfterTagEdit = await service.AnalyzeAsync(
            trackPath, knownFileSize: 55000, knownModifiedAtUtc: t1.AddMinutes(5), knownDurationMs: 200_400);
        Assert.True(cachedAfterTagEdit.HasAnalysis);
        Assert.True(cachedAfterTagEdit.IsFromCache);
        Assert.Equal(1, fakeAnalyzer.Calls);

        // 手动锁定调性
        var withManual = await service.SaveManualKeyAsync(trackPath, "F#:minor", 55000, t1.AddMinutes(5), 200_400);
        Assert.Equal("F#:minor", withManual.ManualKeyOverride);

        // 音频内容被替换（DurationMs 变化 > 1000 ms）-> 自动分析失效并重算，但手动调性仍保留！
        var reanalyzed = await service.AnalyzeAsync(
            trackPath, knownFileSize: 60000, knownModifiedAtUtc: t1.AddMinutes(10), knownDurationMs: 245_000);
        Assert.True(reanalyzed.HasAnalysis);
        Assert.False(reanalyzed.IsFromCache);
        Assert.Equal(2, fakeAnalyzer.Calls);
        Assert.Equal("F#:minor", reanalyzed.ManualKeyOverride);
    }

    // =====================================================================
    // SheetSage2EngineManager: PEP 503 uv wheel resolution & ZIP extraction
    // =====================================================================

    [Fact]
    public void EngineManager_ResolvesLatestUvWinAmd64WheelAndExtractsPeBinary()
    {
        const string html = """
            <!DOCTYPE html>
            <html><body>
            <a href="../../packages/uv-0.8.12-py3-none-win_amd64.whl#sha256=aaa">uv-0.8.12-py3-none-win_amd64.whl</a>
            <a href="../../packages/uv-0.9.9-py3-none-manylinux_2_17_x86_64.whl#sha256=bbb">uv-0.9.9-linux</a>
            <a href="../../packages/uv-0.9.10-py3-none-win_amd64.whl#sha256=ccc">uv-0.9.10-py3-none-win_amd64.whl</a>
            <a href="../../packages/uv-0.9.2-py3-none-win_amd64.whl#sha256=ddd">uv-0.9.2-py3-none-win_amd64.whl</a>
            </body></html>
            """;

        var url = SheetSage2EngineManager.FindLatestUvWinAmd64WheelUrl(
            html,
            new Uri("https://pypi.tuna.tsinghua.edu.cn/simple/uv/"));

        Assert.Equal("https://pypi.tuna.tsinghua.edu.cn/packages/uv-0.9.10-py3-none-win_amd64.whl", url);

        // 构造一个最小合法 .whl (ZIP) 包含带 MZ PE 头的 uv.exe 并验证提取
        var wheelPath = _workspace.Combine("uv-test.whl");
        var extractedExe = _workspace.Combine("bin", "uv.exe");
        using (var archive = ZipFile.Open(wheelPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("uv-0.9.10.data/scripts/uv.exe");
            using var stream = entry.Open();
            var fakePe = new byte[128];
            fakePe[0] = (byte)'M';
            fakePe[1] = (byte)'Z';
            stream.Write(fakePe, 0, fakePe.Length);
        }

        Assert.True(SheetSage2EngineManager.ExtractUvExeFromWheel(wheelPath, extractedExe));
        Assert.True(File.Exists(extractedExe));
        Assert.Equal(128, new FileInfo(extractedExe).Length);
    }

    // =====================================================================
    // SheetSage2WorkerHost: real Python JSON-Lines IPC, progress & unload
    // =====================================================================

    [Fact]
    public async Task WorkerHost_CommunicatesOverJsonLinesAndUnloadsCleanly()
    {
        var pythonExe = FindSystemPython();
        if (pythonExe is null)
        {
            return; // Environment without system python skips live IPC smoke test.
        }

        // 同时做一次真实 scripts/sheetsage2_worker.py 语法检查！
        var locator = new ChordWorkerLocator();
        var realScript = locator.ResolveWorkerScript();
        Assert.NotNull(realScript);

        var mockScript = _workspace.Combine("mock_worker.py");
        File.WriteAllText(mockScript, """
            import json, sys
            sys.stdout.write(json.dumps({"type": "ready", "device": "MockCUDA RTX 3060", "cuda": True}) + "\n")
            sys.stdout.flush()
            for raw in sys.stdin:
                req = json.loads(raw)
                cmd = req.get("cmd")
                if cmd == "shutdown":
                    sys.stdout.write(json.dumps({"type": "bye", "id": req.get("id", "")}) + "\n")
                    sys.stdout.flush()
                    break
                if cmd == "analyze":
                    req_id = req.get("id", "")
                    sys.stdout.write(json.dumps({"type": "progress", "id": req_id, "fraction": 0.5, "stage": "mock decoding"}) + "\n")
                    sys.stdout.flush()
                    sys.stdout.write(json.dumps({
                        "type": "result",
                        "id": req_id,
                        "device": "MockCUDA RTX 3060",
                        "chords": [{"s": 0, "e": 2000, "c": "F:maj7"}, {"s": 2000, "e": 4000, "c": "G:maj/3"}],
                        "keys": [{"s": 0, "e": 4000, "k": "A:minor"}],
                        "downbeats": [{"t": 0, "n": 4, "d": 4}, {"t": 2000, "n": 4, "d": 4}],
                        "sections": [{"s": 0, "e": 2000, "l": "intro"}, {"s": 2000, "e": 4000, "l": "chorus"}]
                    }) + "\n")
                    sys.stdout.flush()
            """);

        var modelDir = _workspace.Combine("fake-model");
        Directory.CreateDirectory(modelDir);
        var pcmPath = _workspace.Combine("sample.f32");
        File.WriteAllBytes(pcmPath, new byte[4096]);

        using var host = new SheetSage2WorkerHost(
            () => (pythonExe, mockScript, modelDir),
            () => 60,
            _logger);

        Assert.False(host.IsRunning);

        var progressStages = new List<string>();
        var progress = new SyncProgress<ChordAnalysisProgress>(p => progressStages.Add(p.Stage));
        var result = await host.AnalyzePcmFileAsync(pcmPath, 24000, progress);

        Assert.True(host.IsRunning);
        Assert.Equal("MockCUDA RTX 3060", result.DeviceDescription);
        Assert.Equal(2, result.Chords.Count);
        Assert.Equal("G:maj/3", result.Chords[1].Symbol);
        Assert.Single(result.KeySegments);
        Assert.Equal("A:minor", result.KeySegments[0].Key);
        Assert.Equal(2, result.Downbeats.Count);
        Assert.NotNull(result.Sections);
        Assert.Equal(2, result.Sections!.Count);
        Assert.Equal("chorus", result.Sections[1].Label);
        Assert.Contains(progressStages, s => s.Contains("mock decoding"));

        await host.UnloadAsync();
        Assert.False(host.IsRunning);
    }

    [Fact]
    public void EngineManager_VenvCheckParser_HandlesReadyMissingAndCudaMismatch()
    {
        var readyCuda = """{"ready": true, "torch": "2.8.0+cu126", "cuda_build": true, "cuda_available": true, "transformers": "4.45.2"}""";
        Assert.True(SheetSage2EngineManager.TryParseVenvCheckOutput(readyCuda, requireCudaBuild: true, out var summary1));
        Assert.Contains("2.8.0+cu126", summary1);
        Assert.Contains("4.45.2", summary1);

        var readyCpuOnly = """{"ready": true, "torch": "2.8.0+cpu", "cuda_build": false, "cuda_available": false, "transformers": "4.45.2"}""";
        Assert.False(SheetSage2EngineManager.TryParseVenvCheckOutput(readyCpuOnly, requireCudaBuild: true, out var cudaReason));
        Assert.Contains("CUDA", cudaReason);
        Assert.True(SheetSage2EngineManager.TryParseVenvCheckOutput(readyCpuOnly, requireCudaBuild: false, out _));

        var missing = """{"ready": false, "missing": "mir_eval", "error": "ModuleNotFoundError: No module named 'mir_eval'"}""";
        Assert.False(SheetSage2EngineManager.TryParseVenvCheckOutput(missing, requireCudaBuild: true, out var missingReason));
        Assert.Contains("mir_eval", missingReason);
    }

    [Fact]
    public void EngineManager_WorkerErrorSummaryAndProxyLogFormat_WorkCleanly()
    {
        var errJson = """{"type":"error","stage":"merge-bf16","endpoint":"https://hf-mirror.com","proxy_configured":true,"message":"connect failed","cause_chain":"OSError: connect failed <- ProxyError: Cannot connect to proxy"}""";
        Assert.True(SheetSage2EngineManager.TryExtractWorkerErrorSummary(errJson, out var summary));
        Assert.Contains("https://hf-mirror.com", summary);
        Assert.Contains("已启用代理", summary);
        Assert.Contains("ProxyError", summary);

        Assert.False(SheetSage2EngineManager.TryExtractWorkerErrorSummary("""{"type":"progress","fraction":0.5,"stage":"downloading"}""", out _));

        Assert.Equal("Direct", SheetSage2EngineManager.FormatProxyModeForLog(new NetworkSettings { ProxyMode = WebProxyMode.Direct }));
        Assert.Equal("System", SheetSage2EngineManager.FormatProxyModeForLog(new NetworkSettings { ProxyMode = WebProxyMode.System }));
        Assert.Equal("http://127.0.0.1:7890", SheetSage2EngineManager.FormatProxyModeForLog(new NetworkSettings
        {
            ProxyMode = WebProxyMode.Custom,
            CustomProxyUrl = "http://127.0.0.1:7890"
        }));
        Assert.Equal("http://***@127.0.0.1:7890", SheetSage2EngineManager.FormatProxyModeForLog(new NetworkSettings
        {
            ProxyMode = WebProxyMode.Custom,
            CustomProxyUrl = "http://user:secret@127.0.0.1:7890"
        }));
    }

    public void Dispose()
    {
        _logger.Dispose();
        _workspace.Dispose();
    }

    private static string? FindSystemPython()
    {
        foreach (var candidate in new[] { "python", "python3" })
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = candidate,
                    Arguments = "--version",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null && proc.WaitForExit(2000) && proc.ExitCode == 0)
                {
                    return candidate;
                }
            }
            catch
            {
                // Try next.
            }
        }

        return null;
    }

    private sealed class FakeChordAnalyzer : IChordAnalyzer
    {
        public int Calls { get; private set; }
        public string EngineId => "sheetsage2-bf16";
        public int EngineVersion => 2;

        public Task<ChordAnalysisResult> AnalyzeAsync(
            string filePath,
            IProgress<ChordAnalysisProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            progress?.Report(new ChordAnalysisProgress(0.5, "fake"));
            return Task.FromResult(new ChordAnalysisResult(
                Chords: [new(0, 2000, "F:maj7"), new(2000, 4000, "G:maj/3")],
                KeySegments: [new(0, 4000, "A:minor")],
                Downbeats: [new(0, 4, 4)],
                EngineId: EngineId,
                EngineVersion: EngineVersion,
                DeviceDescription: "FakeGPU",
                Elapsed: TimeSpan.FromMilliseconds(120),
                Sections: [new(0, 4000, "intro")]));
        }

        public Task UnloadRuntimeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }

    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
