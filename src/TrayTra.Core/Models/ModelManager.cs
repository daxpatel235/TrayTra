using Serilog;

namespace TrayTra.Core.Models;

public enum ModelStatus { ComingSoon, NotInstalled, Downloading, Installed }

/// <summary>A model's state for the UI.</summary>
public readonly record struct ModelState(CatalogModel Model, ModelStatus Status, double Progress, long InstalledBytes);

/// <summary>
/// Downloads and removes models in the background (one download per model at a time; several models
/// can download together). Owned by the app, so a download keeps going when the Settings window closes.
/// Events are raised on a thread-pool thread: UI code must marshal them.
/// </summary>
public sealed class ModelManager : IDisposable
{
    private readonly ModelDownloader _downloader;
    private readonly object _lock = new();
    private readonly Dictionary<string, (CancellationTokenSource Cts, double Progress)> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public ModelManager(ModelStore store, ModelDownloader downloader)
    {
        Store = store;
        _downloader = downloader;
    }

    public ModelStore Store { get; }

    /// <summary>A model's state changed (started, progressed, finished, removed).</summary>
    public event Action<string>? Changed;

    /// <summary>A download ended: (model, error message or null on success; "cancelled" is not reported).</summary>
    public event Action<CatalogModel, string?>? DownloadFinished;

    public ModelState StateOf(CatalogModel m)
    {
        lock (_lock)
        {
            if (_active.TryGetValue(m.Id, out var a))
                return new(m, ModelStatus.Downloading, a.Progress, 0);
        }
        if (!m.IsAvailable)
            return new(m, ModelStatus.ComingSoon, 0, 0);
        return Store.IsInstalled(m)
            ? new(m, ModelStatus.Installed, 1, Store.InstalledBytes(m))
            : new(m, ModelStatus.NotInstalled, 0, 0);
    }

    public IReadOnlyList<ModelState> All() => Store.Catalog.Models.Select(StateOf).ToList();

    public bool IsDownloading(CatalogModel m)
    {
        lock (_lock)
            return _active.ContainsKey(m.Id);
    }

    /// <summary>Starts downloading a model (no-op if it is already downloading).</summary>
    public void Download(CatalogModel m)
    {
        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            if (_disposed || _active.ContainsKey(m.Id))
            {
                cts.Dispose();
                return;
            }
            _active[m.Id] = (cts, 0);
        }
        Changed?.Invoke(m.Id);
        Log.Information("Downloading model {Id} ({Mb:N0} MB)", m.Id, m.DownloadSize / 1048576.0);

        var task = Task.Run(async () =>
        {
            string? error = null;
            bool cancelled = false;
            double lastReported = -1;
            var progress = new SyncProgress<ModelDownloadProgress>(p =>
            {
                lock (_lock)
                {
                    if (_active.TryGetValue(m.Id, out var a))
                        _active[m.Id] = (a.Cts, p.Fraction);
                }
                if (p.Fraction - lastReported >= 0.005 || p.Fraction >= 1)
                {
                    lastReported = p.Fraction;
                    Changed?.Invoke(m.Id);
                }
            });
            try
            {
                await _downloader.InstallAsync(Store, m, progress, cts.Token);
                Log.Information("Model {Id} installed", m.Id);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                Log.Information("Download of model {Id} cancelled (partial files kept to resume)", m.Id);
            }
            catch (Exception ex)
            {
                error = DescribeError(ex);
                Log.Warning(ex, "Download of model {Id} failed", m.Id);
            }
            finally
            {
                lock (_lock)
                {
                    _active.Remove(m.Id);
                    _tasks.Remove(m.Id);
                }
                cts.Dispose();
            }
            Changed?.Invoke(m.Id);
            if (!cancelled)
                DownloadFinished?.Invoke(m, error);
        });
        lock (_lock)
        {
            if (_active.ContainsKey(m.Id))
                _tasks[m.Id] = task;
        }
    }

    internal static string DescribeError(Exception ex) => ex switch
    {
        HttpRequestException { StatusCode: { } code } =>
            $"The download server answered {(int)code} ({code}). Please try again later.",
        HttpRequestException http =>
            $"Download failed: {http.Message.TrimEnd('.')}. Check your internet connection and try again.",
        _ => ex.Message,
    };

    public void Cancel(CatalogModel m)
    {
        lock (_lock)
        {
            if (_active.TryGetValue(m.Id, out var a))
                a.Cts.Cancel();
        }
    }

    /// <summary>
    /// Removes a model. A running download is cancelled first and given a few seconds to let go of
    /// its partial file, so the folder and its partial download are removed completely.
    /// </summary>
    public void Delete(CatalogModel m)
    {
        Task? running;
        lock (_lock)
            _tasks.TryGetValue(m.Id, out running);
        Cancel(m);
        if (running is not null)
        {
            try { running.Wait(TimeSpan.FromSeconds(10)); }
            catch (AggregateException) { /* the download's own error handling has run */ }
        }
        Store.Delete(m);
        Log.Information("Model {Id} removed", m.Id);
        Changed?.Invoke(m.Id);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true; // no new downloads after shutdown
            foreach (var a in _active.Values)
                a.Cts.Cancel();
        }
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to a captured context or the pool).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
