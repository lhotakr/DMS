using System.Text;
using System.Text.Json;

namespace DMS.Core.Quality;

/// <summary>Read/write queue for plant 2000 -> Quality requests. It never writes FASTEC or SAP.</summary>
public sealed class MesQaRegistration
{
    public string Order2000 { get; set; } = string.Empty;
    public string Order9200 { get; set; } = string.Empty;
    public string SapMaterialNumber { get; set; } = string.Empty;
    /// <summary>Original MES product/print version (e.g. 0112345.100.99001).</summary>
    public string MesProductCode { get; set; } = string.Empty;
    public decimal TargetQuantity { get; set; }
    public string Status { get; set; } = "Pending";
    public string RegisteredBy { get; set; } = string.Empty;
    public DateTime RegisteredAt { get; set; }
    public string AcceptedBy { get; set; } = string.Empty;
    public DateTime? AcceptedAt { get; set; }
}

public sealed class MesQaRegistrationStore
{
    private readonly string _path;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    public MesQaRegistrationStore(string dataRootPath)
    {
        var paths = new QualityStoragePaths(dataRootPath);
        _path = Path.Combine(paths.QualityPath, "mes-qa-registrations.json");
    }

    public IReadOnlyList<MesQaRegistration> Load()
    {
        if (!File.Exists(_path)) return Array.Empty<MesQaRegistration>();
        return JsonSerializer.Deserialize<List<MesQaRegistration>>(File.ReadAllText(_path, Encoding.UTF8), JsonOptions)
            ?? new List<MesQaRegistration>();
    }

    private T InExclusiveLock<T>(Func<List<MesQaRegistration>, T> change)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // One writer at a time across DMS clients using a shared Quality folder.
        using var streamLock = new FileStream(_path + ".lock", FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        var rows = Load().ToList();
        var result = change(rows);
        var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(rows, JsonOptions), new UTF8Encoding(false));
            File.Move(temporary, _path, true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return result;
    }

    public MesQaRegistration Register(string order2000, string sapMaterial, decimal targetQuantity, string user, string mesProductCode = "")
    {
        if (string.IsNullOrWhiteSpace(order2000)) throw new ArgumentException("MES order 2000 is required.");
        if (targetQuantity <= 0 || decimal.Truncate(targetQuantity) != targetQuantity || targetQuantity > int.MaxValue)
            throw new InvalidOperationException("MES target quantity must be a positive whole number within Int32 range.");
        return InExclusiveLock(rows =>
        {
            var existing = rows.FirstOrDefault(r => string.Equals(r.Order2000, order2000.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                // Never silently overwrite a pending or accepted request from another user.
                if (existing.TargetQuantity != targetQuantity ||
                    !string.Equals(existing.SapMaterialNumber, sapMaterial?.Trim(), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Registration already exists with different MES data. Resolve it in Quality.");
                var incomingCode = mesProductCode?.Trim() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(existing.MesProductCode) &&
                    !string.IsNullOrWhiteSpace(incomingCode) &&
                    !string.Equals(existing.MesProductCode.Trim(), incomingCode, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Existing registration references another MES print version.");
                // Backward-compatible enrichment of pending records created by v1.2.
                if (string.IsNullOrWhiteSpace(existing.MesProductCode))
                    existing.MesProductCode = incomingCode;
                return existing;
            }
            var request = new MesQaRegistration
            {
                Order2000 = order2000.Trim(), SapMaterialNumber = sapMaterial?.Trim() ?? "",
                MesProductCode = mesProductCode?.Trim() ?? "",
                TargetQuantity = targetQuantity, RegisteredBy = user, RegisteredAt = DateTime.Now
            };
            rows.Add(request);
            return request;
        });
    }

    public IReadOnlyList<MesQaRegistration> RegisterMissing(IEnumerable<MesQaRegistration> candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var incoming = candidates.ToList();
        if (incoming.Count == 0) return Array.Empty<MesQaRegistration>();
        return InExclusiveLock(rows =>
        {
            var known = new HashSet<string>(rows.Select(x => x.Order2000.Trim()), StringComparer.OrdinalIgnoreCase);
            var created = new List<MesQaRegistration>();
            foreach (var candidate in incoming)
            {
                var order = candidate.Order2000?.Trim() ?? string.Empty;
                if (order.Length == 0 || candidate.TargetQuantity <= 0 ||
                    candidate.TargetQuantity > int.MaxValue || decimal.Truncate(candidate.TargetQuantity) != candidate.TargetQuantity ||
                    !known.Add(order)) continue;
                var request = new MesQaRegistration
                {
                    Order2000 = order, SapMaterialNumber = candidate.SapMaterialNumber?.Trim() ?? "",
                    MesProductCode = candidate.MesProductCode?.Trim() ?? "",
                    TargetQuantity = candidate.TargetQuantity, RegisteredBy = candidate.RegisteredBy,
                    RegisteredAt = DateTime.Now, Status = "Pending"
                };
                rows.Add(request);
                created.Add(request);
            }
            return (IReadOnlyList<MesQaRegistration>)created;
        });
    }

    // Validate the pending registration and perform the QA write before changing its state.
    // Queue locking serializes acceptances, but separate JSON files are not a database transaction.
    public void AcceptWithSave(MesQaRegistration expected, string order9200, string user, Action saveQuality)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(saveQuality);
        if (string.IsNullOrWhiteSpace(expected.Order2000) || string.IsNullOrWhiteSpace(order9200))
            throw new ArgumentException("Both order numbers are required.");
        var number = order9200.Trim();
        InExclusiveLock(rows =>
        {
            var item = rows.SingleOrDefault(x => string.Equals(x.Order2000.Trim(), expected.Order2000.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("MES registration was not found.");
            if (item.Status != "Pending")
                throw new InvalidOperationException("MES registration is no longer pending. Refresh the queue.");
            if (!string.IsNullOrWhiteSpace(item.Order9200) && !string.Equals(item.Order9200.Trim(), number, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MES registration references a different QA order.");
            if (rows.Any(x => !ReferenceEquals(x, item) &&
                string.Equals(x.Order9200?.Trim(), number, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Order 9200 is already linked to another MES order.");
            if (item.TargetQuantity != expected.TargetQuantity ||
                !string.Equals(item.SapMaterialNumber?.Trim(), expected.SapMaterialNumber?.Trim(), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.MesProductCode?.Trim(), expected.MesProductCode?.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("MES registration changed. Refresh and confirm again.");
            saveQuality();
            item.Order9200 = number;
            item.Status = "Accepted";
            item.AcceptedBy = user;
            item.AcceptedAt = DateTime.Now;
            return 0;
        });
    }

    public void MarkAccepted(string order2000, string order9200, string user)
    {
        if (string.IsNullOrWhiteSpace(order9200)) throw new ArgumentException("Order 9200 is required.");
        InExclusiveLock(rows =>
        {
            var item = rows.SingleOrDefault(x => string.Equals(x.Order2000, order2000, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("MES registration was not found.");
            if (item.Status == "Accepted" && item.Order9200 == order9200) return 0;
            if (item.Status != "Pending") throw new InvalidOperationException("Registration is already assigned elsewhere.");
            if (rows.Any(x => !ReferenceEquals(x, item) &&
                string.Equals(x.Order9200, order9200, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Order 9200 is already linked to another MES order.");
            item.Order9200 = order9200.Trim();
            item.Status = "Accepted";
            item.AcceptedBy = user;
            item.AcceptedAt = DateTime.Now;
            return 0;
        });
    }
}
