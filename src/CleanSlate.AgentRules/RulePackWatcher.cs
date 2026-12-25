namespace CleanSlate.AgentRules;

/// <summary>
/// Watches rule pack files and reloads on change (hot update).
/// </summary>
public sealed class RulePackWatcher : IDisposable
{
    private readonly FileSystemWatcher? _watcher;
    private readonly string _filePath;
    private readonly AgentRuleLoader _loader = new();
    private readonly object _gate = new();
    private readonly Timer _debounce;
    private AgentRuleLoadResult? _current;
    private bool _disposed;

    public event Action<AgentRuleLoadResult>? Reloaded;

    public RulePackWatcher(string filePath)
    {
        _filePath = filePath;
        _debounce = new Timer(_ => ReloadSafely(), null, Timeout.Infinite, Timeout.Infinite);
        ReloadNow();

        var fullPath = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
        {
            _watcher = new FileSystemWatcher(dir, name)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true,
            };
            _watcher.Changed += (_, _) => ScheduleReload();
            _watcher.Created += (_, _) => ScheduleReload();
            _watcher.Renamed += (_, _) => ScheduleReload();
            _watcher.Error += (_, _) => ScheduleReload();
        }
    }

    public AgentRuleLoadResult? Current
    {
        get
        {
            lock (_gate)
            {
                return _current;
            }
        }
    }

    public void ReloadNow()
    {
        var result = _loader.LoadFile(_filePath);
        lock (_gate)
        {
            _current = result;
        }

        try
        {
            Reloaded?.Invoke(result);
        }
        catch
        {
            // A subscriber exception must not crash the process from a watcher thread.
        }
    }

    private void ScheduleReload()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            _debounce.Change(300, Timeout.Infinite);
        }
        catch (ObjectDisposedException)
        {
            // shutting down
        }
    }

    private void ReloadSafely()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            ReloadNow();
        }
        catch
        {
            // ignore transient IO errors while a file is being replaced
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _watcher?.Dispose();
        _debounce.Dispose();
    }
}