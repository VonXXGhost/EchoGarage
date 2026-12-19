namespace EchoGarage.Infrastructure.Chords;

/// <summary>定位随包附带的 <c>tools\chord\sheetsage2_worker.py</c> 调度脚本（兼容发布目录与开发态向上回溯）。</summary>
public sealed class ChordWorkerLocator
{
    public const string WorkerScriptFileName = "sheetsage2_worker.py";

    private readonly string _baseDirectory;

    public ChordWorkerLocator(string? baseDirectory = null)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
    }

    public string? ResolveWorkerScript()
    {
        var candidates = new List<string>
        {
            Path.Combine(_baseDirectory, "tools", "chord", WorkerScriptFileName),
            Path.Combine(_baseDirectory, "chord", WorkerScriptFileName)
        };

        var dir = new DirectoryInfo(_baseDirectory);
        for (var depth = 0; depth < 6 && dir?.Parent is not null; depth++)
        {
            dir = dir.Parent;
            candidates.Add(Path.Combine(dir.FullName, "tools", "chord", WorkerScriptFileName));
        }

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
