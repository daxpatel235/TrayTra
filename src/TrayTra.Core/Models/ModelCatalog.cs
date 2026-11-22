using System.Text.Json;
using System.Text.Json.Serialization;
using TrayTra.Core.Settings;

namespace TrayTra.Core.Models;

/// <summary>One downloadable file of a model, pinned to an exact version by its SHA-256.</summary>
public sealed record ModelFile
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public required long Size { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>A model in the catalog (models.json): what it is, which languages it serves, and its files.</summary>
public sealed record CatalogModel
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>Short name for menus, e.g. "Parakeet" in "Parakeet (English)"; DisplayName if not set.</summary>
    public string ShortName { get => field.Length > 0 ? field : DisplayName; init => field = value ?? ""; } = "";
    // JSON null becomes empty, so nothing downstream ever sees null.
    public string Title { get; init => field = value ?? ""; } = "";
    public string Description { get; init => field = value ?? ""; } = "";
    public IReadOnlyList<TranscriptLanguage> Languages { get; init => field = value ?? []; } = [];
    public required ModelKind Kind { get; init; }
    public string Encoder { get; init => field = value ?? ""; } = "";
    public string Decoder { get; init => field = value ?? ""; } = "";
    public string Joiner { get; init => field = value ?? ""; } = "";
    public string Model { get; init => field = value ?? ""; } = "";
    public string Tokens { get; init => field = value ?? ""; } = "";
    public string WhisperLanguage { get; init => field = value ?? ""; } = "";
    public string License { get; init => field = value ?? ""; } = "";
    public string Credit { get; init => field = value ?? ""; } = "";
    public string Homepage { get; init => field = value ?? ""; } = "";
    /// <summary>Always needed (the voice activity detector).</summary>
    public bool Required { get; init; }
    public IReadOnlyList<ModelFile> Files { get; init => field = value ?? []; } = [];

    /// <summary>False while a model is listed but its files aren't published yet ("coming soon").</summary>
    [JsonIgnore] public bool IsAvailable => Files.Count > 0;

    [JsonIgnore] public long DownloadSize => Files.Sum(f => f.Size);

    public ModelSpecInfo ToSpec() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        Kind = Kind,
        Encoder = Encoder,
        Decoder = Decoder,
        Joiner = Joiner,
        Model = Model,
        Tokens = Tokens,
        WhisperLanguage = WhisperLanguage,
        License = $"{License} ({Credit})",
    };
}

/// <summary>
/// The list of speech models TrayTra knows (SPEC §4). The built-in catalog ships inside the app
/// (Models/models.json); every file has a pinned URL, size and SHA-256.
/// </summary>
public sealed class ModelCatalog
{
    public const string VadId = "silero-vad";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly Lazy<ModelCatalog> BuiltInCatalog = new(() =>
    {
        using var stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream("TrayTra.Core.Models.models.json")
            ?? throw new InvalidOperationException("The built-in model catalog is missing.");
        return Load(stream);
    });

    public int CatalogVersion { get; init; }
    public IReadOnlyList<CatalogModel> Models { get; init => field = value ?? []; } = [];

    /// <summary>The catalog built into this version of TrayTra.</summary>
    public static ModelCatalog BuiltIn => BuiltInCatalog.Value;

    public static ModelCatalog Load(Stream json)
    {
        var catalog = JsonSerializer.Deserialize<ModelCatalog>(json, Options)
            ?? throw new InvalidDataException("The model catalog is empty.");
        Validate(catalog);
        return catalog;
    }

    public CatalogModel? Find(string id) => Models.FirstOrDefault(m => m.Id.Equals(id, StringComparison.OrdinalIgnoreCase));

    public CatalogModel Vad => Find(VadId) ?? throw new InvalidOperationException("The catalog has no voice activity detector.");

    /// <summary>Recognizers that can transcribe this language, in catalog order (preferred first).</summary>
    public IEnumerable<CatalogModel> ForLanguage(TranscriptLanguage language) =>
        Models.Where(m => m.Kind != ModelKind.Vad && m.Languages.Contains(language));

    /// <summary>
    /// Characters not allowed in ids and file names on ANY supported OS (the Windows set), so a catalog
    /// that passes on Linux can't fail on Windows.
    /// </summary>
    private static bool IsSafeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.StartsWith('.') && name.Trim() == name &&
        name.All(ch => !char.IsControl(ch) && "<>:\"/\\|?*".IndexOf(ch) < 0);

    private static void Validate(ModelCatalog c)
    {
        if (c.Models is null)
            throw new InvalidDataException("The model catalog has no model list.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in c.Models)
        {
            if (m is null || !IsSafeName(m.Id))
                throw new InvalidDataException($"Invalid model id \"{m?.Id}\".");
            if (!ids.Add(m.Id))
                throw new InvalidDataException($"Model \"{m.Id}\" is listed twice.");
            if (m.Files is null || m.Languages is null)
                throw new InvalidDataException($"Model \"{m.Id}\" needs \"Files\" and \"Languages\" lists (they may be empty).");
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // Windows and macOS ignore case
            foreach (var f in m.Files)
            {
                if (f is null || !IsSafeName(f.Name))
                    throw new InvalidDataException($"Model \"{m.Id}\": invalid file name \"{f?.Name}\".");
                if (!names.Add(f.Name))
                    throw new InvalidDataException($"Model \"{m.Id}\": {f.Name} is listed twice.");
                if (!Uri.TryCreate(f.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException($"Model \"{m.Id}\": {f.Name} needs an https URL.");
                if (f.Size <= 0 || f.Sha256 is not { Length: 64 } || !f.Sha256.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException($"Model \"{m.Id}\": {f.Name} needs a size and a SHA-256.");
            }
            if (m.IsAvailable)
            {
                foreach (var needed in new[] { m.Encoder, m.Decoder, m.Joiner, m.Model, m.Tokens }.Where(n => !string.IsNullOrEmpty(n)))
                    if (!names.Contains(needed!))
                        throw new InvalidDataException($"Model \"{m.Id}\" uses {needed}, which is not in its files.");
            }
        }
    }
}
