using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using TrayTra.Core.Models;
using TrayTra.Core.Settings;

namespace TrayTra.Tests;

public sealed class ModelCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TrayTraTests", Guid.NewGuid().ToString("N"));

    public ModelCatalogTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    // ───────────── catalog ─────────────

    [Fact]
    public void Built_in_catalog_covers_every_language_and_the_voice_detector()
    {
        var c = ModelCatalog.BuiltIn;
        foreach (var lang in Enum.GetValues<TranscriptLanguage>())
            Assert.NotEmpty(c.ForLanguage(lang));
        Assert.True(c.Vad.Required);
        Assert.True(c.Find("parakeet-v2-en")!.IsAvailable);
        Assert.True(c.Find("whisper-turbo")!.IsAvailable);
        Assert.Equal("parakeet-v2-en", c.ForLanguage(TranscriptLanguage.English).First().Id);
    }

    [Theory]
    [InlineData(TranscriptLanguage.English, "Parakeet (English)")]
    [InlineData(TranscriptLanguage.Hindi, "IndicConformer (Hindi)")]
    [InlineData(TranscriptLanguage.Hinglish, "Apex (Hinglish)")]
    [InlineData(TranscriptLanguage.Auto, "Auto-detect")] // stays plain
    public void Menus_name_the_model_with_its_language_in_brackets(TranscriptLanguage lang, string expected)
    {
        var model = ModelCatalog.BuiltIn.ForLanguage(lang).First();
        Assert.Equal(expected, LanguageNames.ModelChoice(lang, model));
    }

    [Fact]
    public void Short_name_falls_back_to_the_display_name()
    {
        var m = ModelCatalog.BuiltIn.Find("parakeet-v2-en")! with { ShortName = null! };
        Assert.Equal("Parakeet v2", m.ShortName);
        Assert.Equal("Hindi", LanguageNames.ModelChoice(TranscriptLanguage.Hindi, null)); // nothing in the catalog
    }

    [Fact]
    public void Built_in_files_are_pinned_https_downloads()
    {
        foreach (var f in ModelCatalog.BuiltIn.Models.SelectMany(m => m.Files))
        {
            // Every file comes from a Hugging Face commit: a later push can never change what is downloaded.
            Assert.Matches(@"^https://huggingface\.co/[^/]+/[^/]+/resolve/[0-9a-f]{40}/", f.Url);
        }
    }

    [Fact]
    public void Spec_for_the_worker_carries_the_files_and_whisper_language()
    {
        var s = ModelCatalog.BuiltIn.Find("whisper-turbo")!.ToSpec();
        Assert.Equal(ModelKind.Whisper, s.Kind);
        Assert.Equal("turbo-encoder.int8.onnx", s.Encoder);
        Assert.Equal("", s.WhisperLanguage); // detect
        Assert.Equal("en", ModelCatalog.BuiltIn.Find("hinglish-apex")!.ToSpec().WhisperLanguage);
        Assert.Equal("model.int8.onnx", ModelCatalog.BuiltIn.Find("indicconformer-hi")!.ToSpec().Model);
    }

    [Theory]
    [InlineData("""{ "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Whisper" }, { "Id": "A", "DisplayName": "B", "Kind": "Whisper" } ] }""", "twice")]
    [InlineData("""{ "Models": [ { "Id": "../x", "DisplayName": "A", "Kind": "Whisper" } ] }""", "Invalid model id")]
    [InlineData("""{ "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Whisper", "Files": [ { "Name": "e", "Url": "http://x/e", "Size": 1, "Sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } ] }""", "https")]
    [InlineData("""{ "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Whisper", "Files": [ { "Name": "e", "Url": "https://x/e", "Size": 1, "Sha256": "abc" } ] } ] }""", "SHA-256")]
    [InlineData("""{ "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Whisper", "Files": [ { "Name": "..\\e", "Url": "https://x/e", "Size": 1, "Sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } ] }""", "invalid file name")]
    [InlineData("""{ "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Whisper", "Encoder": "missing.onnx", "Files": [ { "Name": "e", "Url": "https://x/e", "Size": 1, "Sha256": "0000000000000000000000000000000000000000000000000000000000000000" } ] } ] }""", "not in its files")]
    public void Broken_catalogs_are_rejected(string json, string message)
    {
        var ex = Assert.Throws<InvalidDataException>(() => ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(json))));
        Assert.Contains(message, ex.Message);
    }

    // ───────────── store ─────────────

    [Fact]
    public void Installed_means_every_file_present_with_the_right_size()
    {
        var (catalog, model, _) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        Assert.False(store.IsInstalled(model));
        Assert.Null(store.InstalledFor(TranscriptLanguage.Hindi));

        Directory.CreateDirectory(store.DirOf(model));
        File.WriteAllText(store.PathOf(model, "model.onnx"), "short");
        File.WriteAllBytes(store.PathOf(model, "tokens.txt"), Tokens);
        Assert.False(store.IsInstalled(model)); // model.onnx has the wrong size

        File.WriteAllBytes(store.PathOf(model, "model.onnx"), Weights);
        Assert.True(store.IsInstalled(model));
        Assert.Same(model, store.InstalledFor(TranscriptLanguage.Hindi));
    }

    [Fact]
    public void A_language_without_a_model_falls_back_to_one_that_has_one()
    {
        var (catalog, model, _) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        Assert.Equal(TranscriptLanguage.English, store.UsableLanguage(TranscriptLanguage.English)); // nothing installed: unchanged

        Directory.CreateDirectory(store.DirOf(model));
        File.WriteAllBytes(store.PathOf(model, "model.onnx"), Weights);
        File.WriteAllBytes(store.PathOf(model, "tokens.txt"), Tokens);
        Assert.Equal(TranscriptLanguage.Hindi, store.UsableLanguage(TranscriptLanguage.English)); // only Hindi chosen in setup
        Assert.Equal(TranscriptLanguage.Hindi, store.UsableLanguage(TranscriptLanguage.Hindi));
    }

    [Fact]
    public void The_voice_detector_cannot_be_removed()
    {
        var store = new ModelStore(_root, ModelCatalog.BuiltIn);
        Assert.Throws<InvalidOperationException>(() => store.Delete(ModelCatalog.BuiltIn.Vad));
    }

    // ───────────── downloader ─────────────

    [Fact]
    public async Task Download_verifies_and_installs_every_file()
    {
        var (catalog, model, server) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        var seen = new List<double>();
        await new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, new Collect(seen), CancellationToken.None);

        Assert.True(store.IsInstalled(model));
        Assert.Equal(Weights, File.ReadAllBytes(store.PathOf(model, "model.onnx")));
        Assert.False(Directory.Exists(Path.Combine(store.DownloadsDir, model.Id))); // staging cleaned up
        Assert.Equal(1.0, seen[^1]);
    }

    [Fact]
    public async Task An_interrupted_download_resumes_where_it_stopped()
    {
        var (catalog, model, server) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        string staging = Path.Combine(store.DownloadsDir, model.Id);
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "model.onnx.part"), Weights[..1000]); // first 1000 bytes arrived before

        await new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None);

        Assert.Equal(Weights, File.ReadAllBytes(store.PathOf(model, "model.onnx")));
        Assert.Contains(server.Ranges, r => r == "bytes=1000-");
    }

    [Fact]
    public async Task A_tampered_file_is_rejected_and_thrown_away()
    {
        var (catalog, model, server) = TestCatalog();
        server.Corrupt = true;
        var store = new ModelStore(_root, catalog);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None));
        Assert.Contains("integrity", ex.Message);
        Assert.False(store.IsInstalled(model));
        Assert.False(File.Exists(Path.Combine(store.DownloadsDir, model.Id, "model.onnx.part")));
    }

    [Fact]
    public async Task Files_already_installed_with_the_right_content_are_not_downloaded_again()
    {
        var (catalog, model, server) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        Directory.CreateDirectory(store.DirOf(model));
        File.WriteAllBytes(store.PathOf(model, "model.onnx"), Weights);

        await new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None);

        Assert.DoesNotContain(server.Requested, u => u.EndsWith("/model.onnx"));
        Assert.Contains(server.Requested, u => u.EndsWith("/tokens.txt"));
        Assert.True(store.IsInstalled(model));
    }

    [Fact]
    public async Task A_stalled_download_fails_with_a_timeout_instead_of_hanging()
    {
        var (catalog, model, server) = TestCatalog();
        server.Stall = true;
        var store = new ModelStore(_root, catalog);
        var downloader = new ModelDownloader(new HttpClient(server), stallTimeout: TimeSpan.FromMilliseconds(300));

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => downloader.InstallAsync(store, model, null, CancellationToken.None));
        Assert.Contains("stalled", ex.Message);
    }

    [Fact]
    public async Task A_connection_that_closes_early_keeps_the_partial_file_and_resumes()
    {
        var (catalog, model, server) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        server.CutAfter = 1200;
        var ex = await Assert.ThrowsAsync<IOException>(() =>
            new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None));
        Assert.DoesNotContain("SHA-256", ex.Message); // not reported as tampering
        Assert.Equal(1200, new FileInfo(Path.Combine(store.DownloadsDir, model.Id, "model.onnx.part")).Length);

        server.CutAfter = null;
        await new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None);
        Assert.True(store.IsInstalled(model));
        Assert.Contains(server.Ranges, r => r == "bytes=1200-");
    }

    [Theory]
    [InlineData(true, false)]  // 416: the partial file can't be resumed
    [InlineData(false, true)]  // 206 that starts at the wrong offset
    public async Task A_resume_the_server_gets_wrong_starts_the_file_over(bool refuse, bool wrongOffset)
    {
        var (catalog, model, server) = TestCatalog();
        var store = new ModelStore(_root, catalog);
        string staging = Path.Combine(store.DownloadsDir, model.Id);
        Directory.CreateDirectory(staging);
        File.WriteAllBytes(Path.Combine(staging, "model.onnx.part"), Weights[..1000]);
        server.RefuseRange = refuse;
        server.WrongRangeOffset = wrongOffset;

        await Assert.ThrowsAsync<IOException>(() =>
            new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(staging, "model.onnx.part"))); // thrown away, not stuck

        server.RefuseRange = server.WrongRangeOffset = false;
        await new ModelDownloader(new HttpClient(server)).InstallAsync(store, model, null, CancellationToken.None);
        Assert.Equal(Weights, File.ReadAllBytes(store.PathOf(model, "model.onnx")));
    }

    [Fact]
    public void Http_errors_are_described_without_blaming_the_connection_for_a_404()
    {
        string notFound = ModelManager.DescribeError(new HttpRequestException("x", null, HttpStatusCode.NotFound));
        Assert.Contains("404", notFound);
        Assert.DoesNotContain("internet connection", notFound);
        Assert.DoesNotContain("..", ModelManager.DescribeError(new HttpRequestException("No such host is known.")));
    }

    [Fact]
    public void Null_lists_and_roles_in_the_catalog_are_treated_as_empty()
    {
        var c = ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(
            """{ "CatalogVersion": 1, "Models": [ { "Id": "a", "DisplayName": "A", "Kind": "Vad", "Files": null, "Encoder": null } ] }""")));
        Assert.Empty(c.Find("a")!.Files);
        Assert.Equal("", c.Find("a")!.Encoder);
    }

    [Fact]
    public void Ids_invalid_on_Windows_are_rejected_on_every_OS()
    {
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(
            """{ "CatalogVersion": 1, "Models": [ { "Id": "a:b", "DisplayName": "A", "Kind": "Vad" } ] }"""))));
    }

    [Fact]
    public void Two_files_whose_names_differ_only_in_case_are_rejected()
    {
        string json = $$"""
            { "CatalogVersion": 1, "Models": [ { "Id": "m", "DisplayName": "M", "Kind": "Vad", "Model": "e",
              "Files": [ { "Name": "e", "Url": "https://x.test/e", "Size": 1, "Sha256": "{{new string('a', 64)}}" },
                         { "Name": "E", "Url": "https://x.test/E", "Size": 1, "Sha256": "{{new string('b', 64)}}" } ] } ] }
            """;
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public async Task Models_without_files_cannot_be_downloaded()
    {
        var catalog = ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes("""
            { "CatalogVersion": 1, "Models": [ { "Id": "soon", "DisplayName": "Soon", "Languages": [ "Hindi" ],
              "Kind": "NemoCtc", "Model": "model.onnx", "Tokens": "tokens.txt", "Files": [] } ] }
            """)));
        var store = new ModelStore(_root, catalog);
        var comingSoon = catalog.Find("soon")!;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ModelDownloader(new HttpClient()).InstallAsync(store, comingSoon, null, CancellationToken.None));
    }

    // ───────────── helpers ─────────────

    private static readonly byte[] Weights = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();
    private static readonly byte[] Tokens = Encoding.UTF8.GetBytes("<blk> 0\nक 1\n");

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    private static (ModelCatalog, CatalogModel, FakeServer) TestCatalog()
    {
        string json = $$"""
            { "CatalogVersion": 1, "Models": [ {
                "Id": "test-hi", "DisplayName": "Test Hindi", "Languages": [ "Hindi" ], "Kind": "NemoCtc",
                "Model": "model.onnx", "Tokens": "tokens.txt",
                "Files": [
                  { "Name": "model.onnx", "Url": "https://models.test/test-hi/model.onnx", "Size": {{Weights.Length}}, "Sha256": "{{Sha(Weights)}}" },
                  { "Name": "tokens.txt", "Url": "https://models.test/test-hi/tokens.txt", "Size": {{Tokens.Length}}, "Sha256": "{{Sha(Tokens)}}" } ] } ] }
            """;
        var catalog = ModelCatalog.Load(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        var server = new FakeServer(new() { ["/test-hi/model.onnx"] = Weights, ["/test-hi/tokens.txt"] = Tokens });
        return (catalog, catalog.Find("test-hi")!, server);
    }

    private sealed class Collect(List<double> into) : IProgress<ModelDownloadProgress>
    {
        public void Report(ModelDownloadProgress value) => into.Add(value.Fraction);
    }

    /// <summary>Serves files from memory and honours Range requests, like Hugging Face and GitHub.</summary>
    private sealed class FakeServer(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        public bool Corrupt { get; set; }
        /// <summary>Send only this many bytes, then end the response early (a dropped connection).</summary>
        public int? CutAfter { get; set; }
        /// <summary>Send the headers, then never send the body (a stalled connection).</summary>
        public bool Stall { get; set; }
        public bool RefuseRange { get; set; } // answer every Range request with 416
        public bool WrongRangeOffset { get; set; } // answer a Range request from offset 0
        public List<string> Requested { get; } = new();
        public List<string> Ranges { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string path = request.RequestUri!.AbsolutePath;
            Requested.Add(path);
            if (!files.TryGetValue(path, out var body))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            if (Corrupt)
                body = body.Select(b => (byte)(b ^ 0xFF)).ToArray();

            long from = 0;
            var status = HttpStatusCode.OK;
            ContentRangeHeaderValue? contentRange = null;
            if (request.Headers.Range is { } range)
            {
                Ranges.Add(range.ToString());
                if (RefuseRange)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable));
                from = WrongRangeOffset ? 0 : range.Ranges.First().From ?? 0;
                status = HttpStatusCode.PartialContent;
                contentRange = new ContentRangeHeaderValue(from, body.Length - 1, body.Length);
            }
            byte[] slice = body[(int)from..];
            if (CutAfter is int cut)
                slice = slice[..Math.Min(cut, slice.Length)];
            HttpContent content = Stall ? new StreamContent(new StallingStream()) : new ByteArrayContent(slice);
            if (contentRange is not null)
                content.Headers.ContentRange = contentRange;
            return Task.FromResult(new HttpResponseMessage(status) { Content = content });
        }
    }

    /// <summary>A body whose reads never return until cancelled.</summary>
    private sealed class StallingStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
