using System.Text;
using System.Text.Json;

namespace TrayTra.Core.Ipc;

/// <summary>
/// Newline-delimited JSON over any duplex stream (a named pipe in practice).
/// <see cref="SendAsync"/> is safe to call from several threads; reads must come from one reader.
/// </summary>
public sealed class MessageChannel : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Stream _stream;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public MessageChannel(Stream stream)
    {
        _stream = stream;
        _reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        _writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = false, NewLine = "\n" };
    }

    // Same options as settings.json (string enums etc.) but compact: one message per line.
    public static readonly JsonSerializerOptions WireOptions =
        new(Settings.SettingsStore.JsonOptions) { WriteIndented = false };

    public static string Serialize(PipeMessage message) => JsonSerializer.Serialize(message, WireOptions);

    public static PipeMessage? Deserialize(string line) =>
        JsonSerializer.Deserialize<PipeMessage>(line, WireOptions);

    public async Task SendAsync(PipeMessage message, CancellationToken ct = default)
    {
        string line = Serialize(message);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            await _writer.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Returns the next message, or null when the other side closed the connection.</summary>
    public async Task<PipeMessage?> ReceiveAsync(CancellationToken ct = default)
    {
        while (true)
        {
            string? line = await _reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
                return null;
            if (line.Length == 0)
                continue;
            return Deserialize(line);
        }
    }

    private int _disposed;

    /// <summary>
    /// Closes the connection. Safe while a <see cref="ReceiveAsync"/> is pending on another thread
    /// (it then completes with an exception or null). Only the underlying stream is closed: the reader
    /// and writer were created with leaveOpen and own nothing else, and disposing a StreamReader with a
    /// read in flight would throw.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Pipe already broken — nothing left to release.
        }
    }
}
