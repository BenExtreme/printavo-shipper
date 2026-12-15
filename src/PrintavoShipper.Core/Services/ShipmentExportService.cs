using System.Globalization;
using System.Text;
using System.Text.Json;
using PrintavoShipper.Core.Data;
using PrintavoShipper.Core.Interfaces;
using PrintavoShipper.Core.Models;

namespace PrintavoShipper.Core.Services;

public class ShipmentExportService : IShipmentExportService
{
    private static readonly string[] Headers =
    [
        "Shipped", "Order #", "Ship To", "Carrier", "Service", "Boxes", "Tracking Numbers",
        "Billed To", "Cost", "Invoice Fee", "Status", "Test Shipment"
    ];

    private readonly IShipmentRepository _shipmentRepository;

    public ShipmentExportService(IShipmentRepository shipmentRepository)
    {
        _shipmentRepository = shipmentRepository;
    }

    public async Task<ShipmentExportResult> ExportCsvAsync(DateTime fromDate, DateTime toDate, string filePath, CancellationToken ct = default)
    {
        var (archived, unreadable) = await ReadArchivesAsync(DbPathProvider.GetArchiveFolder(), ct);

        // Live rows first: if the app was interrupted between writing an
        // archive file and deleting its rows, the live copy is the current one.
        var shipments = (await _shipmentRepository.GetAllAsync(ct))
            .Concat(archived)
            .Where(s => s.ShippedDateGroupKey >= fromDate.Date && s.ShippedDateGroupKey <= toDate.Date)
            .DistinctBy(s => (s.Id, s.FirstTrackingNumber))
            .OrderBy(s => s.CreatedAt)
            .ToList();

        // The BOM is what makes Excel read the file as UTF-8.
        await File.WriteAllTextAsync(filePath, BuildCsv(shipments), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);
        return new ShipmentExportResult(shipments.Count, unreadable);
    }

    private static async Task<(List<ShipmentRecord> Records, List<string> Unreadable)> ReadArchivesAsync(string folder, CancellationToken ct)
    {
        var records = new List<ShipmentRecord>();
        var unreadable = new List<string>();
        foreach (var file in Directory.GetFiles(folder, "*.json"))
        {
            try
            {
                await using var stream = File.OpenRead(file);
                records.AddRange(await JsonSerializer.DeserializeAsync<List<ShipmentRecord>>(stream, cancellationToken: ct) ?? []);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                unreadable.Add(Path.GetFileName(file));
            }
        }

        return (records, unreadable);
    }

    public static string BuildCsv(IEnumerable<ShipmentRecord> shipments)
    {
        var csv = new StringBuilder();
        csv.AppendJoin(',', Headers).Append("\r\n");
        foreach (var s in shipments)
        {
            csv.AppendJoin(',',
                s.LocalCreatedAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                Text(s.PrintavoVisualId),
                Text(s.ShipToCompanyName),
                s.Carrier == ShipmentCarrier.FedEx ? "FedEx" : "UPS",
                Text(s.ServiceLevelName),
                s.PackageCount.ToString(CultureInfo.InvariantCulture),
                Text(string.Join("; ", s.TrackingNumbers)),
                Text(BilledTo(s)),
                Money(s.TotalCost),
                Money(s.InvoiceFeeAmount),
                s.Status.ToString(),
                s.IsTestShipment ? "Yes" : "No");
            csv.Append("\r\n");
        }

        return csv.ToString();
    }

    private static string BilledTo(ShipmentRecord s) =>
        s.BillingType == ShipmentBillingType.OwnAccount
            ? $"Own account {s.BillingAccountNumber}".TrimEnd()
            : $"{s.BillingAccountLabel} {s.BillingAccountNumber}".Trim();

    private static string Money(decimal? amount) => amount?.ToString("0.00", CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        if (value.Length > 11 && value.All(char.IsAsciiDigit))
        {
            // Excel turns a long all-digit value (a FedEx tracking number)
            // into 1.23457E+11; ="..." keeps it as text.
            value = $"=\"{value}\"";
        }
        else if (value[0] is '=' or '+' or '-' or '@' or '\t')
        {
            // Company names and the like come from customers — never let one
            // be read as a formula.
            value = "'" + value;
        }

        return value.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
