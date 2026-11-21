namespace TrayTra.Core.Models;

/// <summary>Which sherpa-onnx recognizer family a model uses.</summary>
public enum ModelKind
{
    /// <summary>NeMo transducer (Parakeet TDT): encoder/decoder/joiner + tokens.</summary>
    NemoTransducer,
    /// <summary>Whisper encoder/decoder + tokens (Phase 4).</summary>
    Whisper,
}

/// <summary>An installed speech model: where it lives and which files to load.</summary>
public sealed record ModelSpecInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required ModelKind Kind { get; init; }
    public required string Encoder { get; init; }
    public required string Decoder { get; init; }
    public string Joiner { get; init; } = "";
    public required string Tokens { get; init; }
    public required string License { get; init; }
}

/// <summary>
/// Models known in Phase 1. Phase 4 replaces this with the versioned models.json catalog
/// (with URLs, sizes and SHA-256) and the in-app model manager.
/// </summary>
public static class BuiltInModels
{
    public static readonly ModelSpecInfo ParakeetV2English = new()
    {
        Id = "parakeet-v2-en",
        DisplayName = "Parakeet v2",
        Kind = ModelKind.NemoTransducer,
        Encoder = "encoder.int8.onnx",
        Decoder = "decoder.int8.onnx",
        Joiner = "joiner.int8.onnx",
        Tokens = "tokens.txt",
        License = "CC-BY-4.0 (NVIDIA)",
    };

    public const string SileroVadId = "silero-vad";
    public const string SileroVadFile = "silero_vad.onnx";

    public static string ModelDir(string modelsRoot, ModelSpecInfo m) => Path.Combine(modelsRoot, m.Id);

    public static string VadPath(string modelsRoot) => Path.Combine(modelsRoot, SileroVadId, SileroVadFile);

    /// <summary>True when every file the model needs is present.</summary>
    public static bool IsInstalled(string modelsRoot, ModelSpecInfo m)
    {
        string dir = ModelDir(modelsRoot, m);
        return new[] { m.Encoder, m.Decoder, m.Joiner, m.Tokens }
            .Where(f => f.Length > 0)
            .All(f => File.Exists(Path.Combine(dir, f)));
    }
}
