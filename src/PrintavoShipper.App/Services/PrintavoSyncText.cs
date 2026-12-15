using PrintavoShipper.Core.Models;

namespace PrintavoShipper.App.Services;

/// <summary>The one-line Printavo status under a finished shipment, for both carriers' cards.</summary>
public static class PrintavoSyncText
{
    public static string Describe(ShipmentRecord? record)
    {
        // Not linked to an order (New Shipment) — nothing is ever sent to Printavo.
        if (record is null || string.IsNullOrWhiteSpace(record.PrintavoOrderId))
        {
            return string.Empty;
        }

        var hasTask = !string.IsNullOrWhiteSpace(record.PrintavoTaskId);
        var hasFee = !string.IsNullOrWhiteSpace(record.PrintavoFeeId);
        var parts = new List<string>();

        if (record.Status == ShipmentStatus.Voided)
        {
            if (record.CustomerNoteAppended)
            {
                parts.Add("tracking number not removed from the customer note");
            }

            if (hasTask)
            {
                parts.Add("shipping-cost task not removed");
            }

            if (hasFee)
            {
                parts.Add("shipping fee not removed from the invoice");
            }

            return parts.Count == 0
                ? "Printavo: nothing left on the order from this shipment"
                : $"Printavo: {string.Join("; ", parts)}";
        }

        if (record.UseCombinedTaskWriteBack || record.BillingType == ShipmentBillingType.OwnAccount)
        {
            parts.Add(hasTask ? "task created" : "task not created");
        }

        if (!record.UseCombinedTaskWriteBack)
        {
            parts.Add(record.CustomerNoteAppended ? "customer note updated" : "customer note not updated");
        }

        if (record.InvoiceFeeAmount is not null)
        {
            parts.Add(hasFee ? "shipping fee added" : "shipping fee not added");
        }

        return $"Printavo: {string.Join("; ", parts)}";
    }
}
