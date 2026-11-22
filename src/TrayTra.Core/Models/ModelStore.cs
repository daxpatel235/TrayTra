using TrayTra.Core.Settings;

namespace TrayTra.Core.Models;

/// <summary>
/// The installed models on this computer: one folder per model id under the models root
/// (Windows: C:\ProgramData\TrayTra\models). Unfinished downloads live in ".downloads".
/// </summary>
public sealed class ModelStore
{
    public ModelStore(string root, ModelCatalog catalog)
    {
        Root = root;
        Catalog = catalog;
    }

    public string Root { get; }
    public ModelCatalog Catalog { get; }

    /// <summary>Partial downloads, one sub-folder per model (resumed on the next attempt).</summary>
    public string DownloadsDir => Path.Combine(Root, ".downloads");

    public string DirOf(CatalogModel m) => Path.Combine(Root, m.Id);

    public string PathOf(CatalogModel m, string fileName) => Path.Combine(DirOf(m), fileName);

    /// <summary>
    /// Every file is present with the catalog's size. (The full SHA-256 is checked when a file is
    /// downloaded; checking 600 MB on every start would be slow.)
    /// </summary>
    public bool IsInstalled(CatalogModel m)
    {
        if (!m.IsAvailable)
            return false;
        foreach (var f in m.Files)
        {
            var info = new FileInfo(PathOf(m, f.Name));
            if (!info.Exists || info.Length != f.Size)
                return false;
        }
        return true;
    }

    public long InstalledBytes(CatalogModel m)
    {
        string dir = DirOf(m);
        return Directory.Exists(dir)
            ? new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length)
            : 0;
    }

    /// <summary>The installed recognizer for a language (catalog order), or null.</summary>
    public CatalogModel? InstalledFor(TranscriptLanguage language) =>
        Catalog.ForLanguage(language).FirstOrDefault(IsInstalled);

    /// <summary>
    /// The language to use when <paramref name="current"/> has no installed model: the first language
    /// that does (English, Hindi, Hinglish, then Auto-detect). For example, someone who installed only the
    /// Hindi model in setup starts in Hindi. Returns <paramref name="current"/> when it works or nothing is installed.
    /// </summary>
    public TranscriptLanguage UsableLanguage(TranscriptLanguage current)
    {
        if (InstalledFor(current) is not null)
            return current;
        foreach (var lang in new[] { TranscriptLanguage.English, TranscriptLanguage.Hindi, TranscriptLanguage.Hinglish, TranscriptLanguage.Auto })
            if (InstalledFor(lang) is not null)
                return lang;
        return current;
    }

    public bool IsVadInstalled => IsInstalled(Catalog.Vad);

    public string VadPath => PathOf(Catalog.Vad, Catalog.Vad.Model);

    /// <summary>Removes a model's folder and any partial download of it.</summary>
    public void Delete(CatalogModel m)
    {
        if (m.Required)
            throw new InvalidOperationException($"{m.DisplayName} is needed by every language and can't be removed.");
        foreach (string dir in new[] { DirOf(m), Path.Combine(DownloadsDir, m.Id) })
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
    }
}
