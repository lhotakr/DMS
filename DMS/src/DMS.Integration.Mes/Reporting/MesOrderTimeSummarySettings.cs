using System.Text.Json;
using System.Text.Json.Serialization;

namespace DMS.Integration.Mes.Reporting;

/// <summary>Shared report rules, independent of the current selection or user.</summary>
public sealed class MesOrderTimeSummarySettings
{
    [JsonRequired]
    public int[] ProductionAvailabilityCodes { get; init; } = new[] { 1, 3 };
    [JsonRequired]
    public int[] DowntimeAvailabilityCodes { get; init; } = new[] { 2 };
    [JsonRequired]
    public string[] ExcludedPersonStateNames { get; init; } = new[] { "Přestavba na novou zakázku" };

    public MesOrderTimeSummarySettings Validated()
    {
        if (ProductionAvailabilityCodes == null || DowntimeAvailabilityCodes == null ||
            ExcludedPersonStateNames == null ||
            ProductionAvailabilityCodes.Concat(DowntimeAvailabilityCodes).Any(c => c is not (1 or 2 or 3)))
            throw new InvalidDataException("Invalid MESORD rules: availability codes must be 1, 2 or 3.");
        if (ProductionAvailabilityCodes.Intersect(DowntimeAvailabilityCodes).Any())
            throw new InvalidDataException("Invalid MESORD rules: production and downtime must be disjoint.");
        if (ExcludedPersonStateNames.Any(s => s == null || s.Contains('\r') || s.Contains('\n')))
            throw new InvalidDataException("Invalid MESORD rules: each excluded state must have a single-line name.");

        return new MesOrderTimeSummarySettings
        {
            ProductionAvailabilityCodes = ProductionAvailabilityCodes.Distinct().OrderBy(c => c).ToArray(),
            DowntimeAvailabilityCodes = DowntimeAvailabilityCodes.Distinct().OrderBy(c => c).ToArray(),
            ExcludedPersonStateNames = ExcludedPersonStateNames.Select(s => s.Trim()).Where(s => s.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string GetSharedPath(string dataRoot) =>
        Path.Combine(dataRoot, "Data", "MES", "mesord-report-settings.json");

    // Distinguish a missing file (first use) from unreadable/corrupt data.
    public static (MesOrderTimeSummarySettings Rules, string? Revision) Load(string path)
    {
        string? text;
        try { text = File.ReadAllText(path); }
        catch (FileNotFoundException) { text = null; }
        catch (DirectoryNotFoundException)
        {
            // Validate that the configured DMS data root is reachable before using defaults.
            // Data/MES may not have been created on the first run.
            var dataRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", ".."));
            _ = File.GetAttributes(dataRoot);
            text = null;
        }
        var rules = text == null ? new MesOrderTimeSummarySettings() :
            JsonSerializer.Deserialize<MesOrderTimeSummarySettings>(text, JsonOptions)
                ?? throw new InvalidDataException("Empty MESORD settings.");
        return (rules.Validated(), text);
    }

    public static (MesOrderTimeSummarySettings Previous, MesOrderTimeSummarySettings Saved) Save(
        string path, string? expectedRevision, MesOrderTimeSummarySettings rules)
    {
        var validated = rules.Validated();
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Missing shared directory.");
        Directory.CreateDirectory(directory);
        // All writers use the same persistent lock file. FileShare.None works over SMB.
        using var guard = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var current = Load(path);
        if (!string.Equals(current.Revision, expectedRevision, StringComparison.Ordinal))
            throw new IOException("MESORD settings changed since opening this dialog. Reopen it before saving.");
        var temp = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(validated, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        return (current.Rules, validated);
    }
}
