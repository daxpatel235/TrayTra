using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace TrayTra.Core.Models;

/// <summary>Progress of a model download: bytes done of the model's total.</summary>
public readonly record struct ModelDownloadProgress(string ModelId, long BytesDone, long BytesTotal, string CurrentFile)
{
    public double Fraction => BytesTotal > 0 ? Math.Clamp((double)BytesDone / BytesTotal, 0, 1) : 0;
}

/// <summary>
/// Downloads a model's files from their pinned URLs. Each file goes to ".downloads/&lt;id&gt;/&lt;name&gt;.part",
/// resumes where an interrupted download stopped, must match the catalog's size and SHA-256, and only
/// then is moved into the model folder. A file already installed with the right content is kept.
/// This is the only network access TrayTra makes besides the installer (models only; no audio or text).
/// </summary>
public sealed class ModelDownloader
{
    private const int BufferSize = 1 << 20;
    private readonly HttpClient _http;
    private readonly TimeSpan _stallTimeout;

    /// <param name="stallTimeout">How long a download may receive nothing before it fails (default 60 s).</param>
    public ModelDownloader(HttpClient http, TimeSpan? stallTimeout = null)
    {
        _http = http;
        _stallTimeout = stallTimeout ?? TimeSpan.FromSeconds(60);
    }

    /// <summary>
    /// A client with TrayTra's generic user agent. No overall timeout (files are large); instead a
    /// 30 s connect timeout and, per download, a stall timeout on every read.
    /// </summary>
    public static HttpClient CreateHttpClient(string version)
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(30),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("TrayTra", version));
        return http;
    }

    public async Task InstallAsync(ModelStore store, CatalogModel model, IProgress<ModelDownloadProgress>? progress, CancellationToken ct)
    {
        if (!model.IsAvailable)
            throw new InvalidOperationException($"{model.DisplayName} can't be downloaded yet.");

        string staging = Path.Combine(store.DownloadsDir, model.Id);
        string target = store.DirOf(model);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(target);

        long total = model.DownloadSize, before = 0;
        foreach (var file in model.Files)
        {
            ct.ThrowIfCancellationRequested();
            string final = Path.Combine(target, file.Name);
            if (await HasContentAsync(final, file, ct))
            {
                before += file.Size;
                progress?.Report(new(model.Id, before, total, file.Name));
                continue;
            }

            string part = Path.Combine(staging, file.Name + ".part");
            long done = before;
            await DownloadFileAsync(file, part, bytes => progress?.Report(new(model.Id, done + bytes, total, file.Name)), ct);
            if (!await HasContentAsync(part, file, ct))
            {
                File.Delete(part); // corrupt or tampered: start this file again next time
                throw new InvalidDataException($"{file.Name} failed its integrity check (SHA-256). Please try again.");
            }
            File.Move(part, final, overwrite: true);
            before += file.Size;
            progress?.Report(new(model.Id, before, total, file.Name));
        }

        try { Directory.Delete(staging, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private async Task DownloadFileAsync(ModelFile file, string part, Action<long> onBytes, CancellationToken ct)
    {
        long have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > file.Size)
        {
            File.Delete(part);
            have = 0;
        }
        if (have == file.Size)
            return;

        using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
        if (have > 0)
            request.Headers.Range = new RangeHeaderValue(have, null);
        using var response = await WithStallTimeout(t => _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, t), file, ct);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(part); // the partial file doesn't fit this file any more: start over next time
            throw new IOException($"The download of {file.Name} couldn't be resumed. Please try again.");
        }
        if (have > 0 && response.StatusCode == HttpStatusCode.OK)
            have = 0; // the server ignored the range: start over
        response.EnsureSuccessStatusCode();
        if (have > 0 && response.Content.Headers.ContentRange is { } range && (range.From != have || range.Length is { } len && len != file.Size))
        {
            File.Delete(part); // the server answered from another offset or for another file
            throw new IOException($"The server sent an unexpected part of {file.Name}. Please try again.");
        }

        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        var buffer = new byte[BufferSize];
        long written = have;
        onBytes(written);
        int read;
        while ((read = await WithStallTimeout(t => source.ReadAsync(buffer, t).AsTask(), file, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            if (written > file.Size)
                throw new InvalidDataException($"{file.Name} is larger than expected.");
            onBytes(written);
        }
        if (written < file.Size) // the connection ended early: keep what arrived and resume next time
            throw new IOException($"The connection closed before {file.Name} finished downloading. Please try again.");
    }

    /// <summary>
    /// Runs one network step; if nothing comes back within the stall timeout it fails with a
    /// TimeoutException (not a cancellation, which would look like the user pressed Cancel).
    /// </summary>
    private async Task<T> WithStallTimeout<T>(Func<CancellationToken, Task<T>> step, ModelFile file, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_stallTimeout);
        try
        {
            return await step(stall.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The download of {file.Name} stalled (no data for {_stallTimeout.TotalSeconds:N0} s). Check your connection and try again.");
        }
    }

    /// <summary>True when the file exists with the expected size and SHA-256.</summary>
    internal static async Task<bool> HasContentAsync(string path, ModelFile file, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != file.Size)
            return false;
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexStringLower(hash) == file.Sha256.ToLowerInvariant();
    }
}
