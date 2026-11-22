using System.Text.RegularExpressions;
using TrayTra.Core.Models;

namespace TrayTra.Tests;

/// <summary>
/// The setup program offers the catalog's models: tools\build-installer.ps1 generates its language list
/// from models.json, so TrayTra.iss must not carry model files of its own.
/// </summary>
public class InstallerSyncTests
{
    private static string Iss([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "installer", "TrayTra.iss"));

    [Fact]
    public void Installer_takes_its_models_from_the_catalog()
    {
        string iss = Iss();
        Assert.Contains("models-components.iss", iss);
        Assert.Contains("models-code.iss", iss);
        foreach (var file in ModelCatalog.BuiltIn.Models.SelectMany(m => m.Files))
        {
            Assert.DoesNotContain(file.Url, iss);
            Assert.DoesNotContain(file.Sha256, iss);
        }
    }

    [Fact]
    public void Every_model_id_makes_a_unique_setup_component_name()
    {
        // build-installer.ps1: component name = id with every other character replaced by '_'.
        var names = ModelCatalog.BuiltIn.Models.Select(m => Regex.Replace(m.Id, "[^A-Za-z0-9]", "_")).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
