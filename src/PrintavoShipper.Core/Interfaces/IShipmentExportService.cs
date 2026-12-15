namespace PrintavoShipper.Core.Interfaces;

/// <param name="UnreadableArchives">Archive files that couldn't be read, so the export may be missing shipments.</param>
public record ShipmentExportResult(int ShipmentCount, IReadOnlyList<string> UnreadableArchives);

public interface IShipmentExportService
{
    /// <summary>Writes every shipment made from one local date through another (inclusive) to a CSV file — including ones already moved out of Shipment History into archive files.</summary>
    Task<ShipmentExportResult> ExportCsvAsync(DateTime fromDate, DateTime toDate, string filePath, CancellationToken ct = default);
}
