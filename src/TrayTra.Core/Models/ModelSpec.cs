namespace TrayTra.Core.Models;

/// <summary>Which sherpa-onnx recognizer family a model uses.</summary>
public enum ModelKind
{
    /// <summary>NeMo transducer (Parakeet TDT): encoder/decoder/joiner + tokens.</summary>
    NemoTransducer,
    /// <summary>NeMo CTC (IndicConformer): one model file + tokens.</summary>
    NemoCtc,
    /// <summary>Whisper encoder/decoder + tokens (Hinglish fine-tune, turbo for Auto-detect).</summary>
    Whisper,
    /// <summary>Silero voice activity detector (not a recognizer).</summary>
    Vad,
}

/// <summary>
/// What the worker needs to load a recognizer: its kind and file names inside the model folder.
/// Sent with every job (see <see cref="Ipc.TranscriptionJob"/>); built from a <see cref="CatalogModel"/>.
/// </summary>
public sealed record ModelSpecInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required ModelKind Kind { get; init; }
    public string Encoder { get; init; } = "";
    public string Decoder { get; init; } = "";
    public string Joiner { get; init; } = "";
    /// <summary>Single-file models (NeMo CTC).</summary>
    public string Model { get; init; } = "";
    public required string Tokens { get; init; }
    /// <summary>Whisper decoding language ("en", "hi"…); empty = detect it.</summary>
    public string WhisperLanguage { get; init; } = "";
    public required string License { get; init; }
}
