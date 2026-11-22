namespace TrayTra.Core.Settings;

/// <summary>User-facing names for <see cref="TranscriptLanguage"/>.</summary>
public static class LanguageNames
{
    /// <summary>"English", "Hindi", "Hinglish", or "Auto-detect".</summary>
    public static string Describe(TranscriptLanguage language) => language switch
    {
        TranscriptLanguage.Auto => "Auto-detect",
        _ => language.ToString(),
    };

    /// <summary>
    /// The model choice as menus show it: "Parakeet (English)", "IndicConformer (Hindi)",
    /// "Apex (Hinglish)". Auto-detect stays plain, and so does a language with no model in the catalog.
    /// </summary>
    public static string ModelChoice(TranscriptLanguage language, Models.CatalogModel? model) =>
        language == TranscriptLanguage.Auto || model is null
            ? Describe(language)
            : $"{model.ShortName} ({Describe(language)})";
}
