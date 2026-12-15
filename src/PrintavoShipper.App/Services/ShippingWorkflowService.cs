using System.IO;
using Microsoft.Extensions.Logging;
using PrintavoShipper.Core.Interfaces;
using PrintavoShipper.Core.Models;
using PrintavoShipper.FedEx;
using PrintavoShipper.Printavo;
using PrintavoShipper.Ups;

namespace PrintavoShipper.App.Services;

public class ShippingWorkflowService : IShippingWorkflowService
{
    private readonly IUpsClient _upsClient;
    private readonly IFedExClient _fedExClient;
    private readonly ILabelPrintService _labelPrintService;
    private readonly IShipmentRepository _shipmentRepository;
    private readonly ILogger<ShippingWorkflowService> _logger;
    private readonly ISettingsService _settingsService;
    private readonly IPrintavoClient _printavoClient;

    // Both only ever touched on the UI thread: every call starts there and no
    // await in this class leaves its context. The service is one instance for
    // the app's lifetime (Scoped, resolved from the root), so all screens share them.
    private readonly HashSet<int> _finishingShipmentIds = new();
    private int _operationsInProgress;

    public ShippingWorkflowService(
        IUpsClient upsClient,
        IFedExClient fedExClient,
        ILabelPrintService labelPrintService,
        IShipmentRepository shipmentRepository,
        ISettingsService settingsService,
        IPrintavoClient printavoClient,
        ILogger<ShippingWorkflowService> logger)
    {
        _logger = logger;
        _upsClient = upsClient;
        _fedExClient = fedExClient;
        _labelPrintService = labelPrintService;
        _shipmentRepository = shipmentRepository;
        _settingsService = settingsService;
        _printavoClient = printavoClient;
    }

    public bool IsShipmentInProgress => _operationsInProgress > 0;

    private async Task<T> TrackAsync<T>(Func<Task<T>> operation)
    {
        _operationsInProgress++;
        try
        {
            return await operation();
        }
        finally
        {
            _operationsInProgress--;
        }
    }

    public Task<ShipAndPrintOutcome> ShipAndPrintAsync(ShipAndPrintInput input, CancellationToken ct = default) =>
        TrackAsync(() => ShipAndPrintCoreAsync(input, ct));

    public Task<ShipAndPrintOutcome> ShipAndPrintAsync(FedExShipAndPrintInput input, CancellationToken ct = default) =>
        TrackAsync(() => ShipAndPrintCoreAsync(input, ct));

    private async Task<ShipAndPrintOutcome> ShipAndPrintCoreAsync(ShipAndPrintInput input, CancellationToken ct)
    {
        var upsRequest = new UpsShipmentRequest(
            input.ShipFrom,
            input.ShipTo,
            input.ShipperAccountNumber,
            input.BillingType,
            input.BillingAccountNumber,
            input.BillingAccountPostalCode,
            input.BillingAccountCountryCode,
            input.ServiceCode,
            input.ServiceDescription,
            input.Packages,
            $"Order #{input.PrintavoVisualId}",
            input.ReferenceNumber1,
            input.ReferenceNumber2,
            input.EnableQuantumView,
            input.QuantumViewPrimaryEmail,
            input.QuantumViewSecondaryEmail);

        // Read before buying: nothing after the purchase should be able to fail it.
        var isTest = (await _settingsService.GetSettingsAsync(ct)).UpsEnvironment != UpsEnvironment.Production;
        var result = await _upsClient.CreateShipmentAsync(upsRequest, ct);
        var warnings = new List<string>();
        var record = BuildShipmentRecord(input, result, warnings);
        record.IsTestShipment = isTest;
        var labelBytesByPackage = result.Packages.Select(p => p.LabelImageBytes).ToList();

        return await FinishShipmentAsync(record, labelBytesByPackage, LabelSourceFormat.Gif, warnings, ct);
    }

    private async Task<ShipAndPrintOutcome> ShipAndPrintCoreAsync(FedExShipAndPrintInput input, CancellationToken ct)
    {
        var fedExRequest = new FedExShipmentRequest(
            input.ShipFrom,
            input.ShipTo,
            input.ShipperAccountNumber,
            input.BillingType,
            input.BillingAccountNumber,
            input.BillingAccountPostalCode,
            input.BillingAccountCountryCode,
            input.ServiceType,
            input.ServiceDescription,
            input.Packages,
            $"Order #{input.PrintavoVisualId}",
            input.ReferenceNumber1,
            input.ReferenceNumber2);

        var isTest = (await _settingsService.GetSettingsAsync(ct)).FedExEnvironment != FedExEnvironment.Production;
        var result = await _fedExClient.CreateShipmentAsync(fedExRequest, ct);
        var warnings = new List<string>();
        var record = BuildShipmentRecord(input, result, warnings);
        record.IsTestShipment = isTest;
        var labelBytesByPackage = result.Packages.Select(p => p.LabelImageBytes).ToList();

        return await FinishShipmentAsync(record, labelBytesByPackage, LabelSourceFormat.Pdf, warnings, ct);
    }

    /// <summary>
    /// The part of "Ship &amp; Print" that's genuinely carrier-agnostic once a
    /// ShipmentRecord + raw label bytes exist: persist the record, print each
    /// label, run the Printavo write-back, and persist the results. Shared by
    /// both ShipAndPrintAsync overloads so this orchestration logic — which
    /// must stay correct for UPS — is never duplicated per carrier.
    ///
    /// The label is already paid for by the time this runs, so the record is
    /// saved before anything else — a crash or a hung printer driver must not
    /// lose it — and nothing here throws: an exception would read as "Shipment
    /// failed" and invite staff to buy the label twice.
    ///
    /// Printing and the write-back run concurrently: they're independent
    /// (they set different fields on the record, and both continuations run
    /// on the caller's UI context, so there's no data race), and the save
    /// final save waits for both so it captures PrintedAt + the Printavo results.
    /// </summary>
    private async Task<ShipAndPrintOutcome> FinishShipmentAsync(
        ShipmentRecord record,
        IReadOnlyList<byte[]> labelBytesByPackage,
        LabelSourceFormat sourceFormat,
        List<string> warnings,
        CancellationToken ct)
    {
        try
        {
            await _shipmentRepository.SaveAsync(record, ct);
        }
        catch (Exception ex)
        {
            // Not reported yet — the save below tries again.
            _logger.LogError(ex, "Couldn't save shipment {Tracking} right after purchase.", record.FirstTrackingNumber);
        }

        var finishingId = record.Id;
        _finishingShipmentIds.Add(finishingId);
        try
        {
            var printTask = PrintLabelsAsync(record, labelBytesByPackage, sourceFormat, ct);
            var writeBackTask = PerformPrintavoWriteBackAsync(record, ct);
            await Task.WhenAll(printTask, writeBackTask);

            if (await printTask is { } printWarning)
            {
                warnings.Add(printWarning);
            }

            try
            {
                await _shipmentRepository.SaveAsync(record, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Couldn't save shipment {Tracking}.", record.FirstTrackingNumber);
                warnings.Add(
                    $"The label was purchased (tracking {record.FirstTrackingNumber}) but couldn't be fully saved to Shipment History: {ex.Message} Don't ship this again.");
            }

            return new ShipAndPrintOutcome(record, warnings.Count > 0 ? string.Join(" ", warnings) : null, await writeBackTask);
        }
        finally
        {
            _finishingShipmentIds.Remove(finishingId);
        }
    }

    /// <summary>
    /// Copies the latest saved Printavo/void state onto a record some screen
    /// loaded earlier. The same shipment can be open on both its order and
    /// Shipment History, and acting on the older copy would create a second
    /// task or note for a step the other one already finished.
    /// </summary>
    private async Task RefreshSyncStateAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (_finishingShipmentIds.Contains(record.Id))
        {
            throw new InvalidOperationException("This shipment is still printing and syncing with Printavo. Try again in a moment.");
        }

        if (await _shipmentRepository.GetByIdAsync(record.Id, ct) is not { } saved)
        {
            return;
        }

        record.Status = saved.Status;
        record.VoidedAt = saved.VoidedAt;
        record.PrintavoTaskId = saved.PrintavoTaskId;
        record.CustomerNoteAppended = saved.CustomerNoteAppended;
        record.PrintavoFeeId = saved.PrintavoFeeId;
    }

    /// <summary>
    /// Prints every package's label in order as one print job, stamping
    /// PrintedAt on each package; returns a warning instead of throwing.
    /// </summary>
    private async Task<string?> PrintLabelsAsync(
        ShipmentRecord record,
        IReadOnlyList<byte[]> labelBytesByPackage,
        LabelSourceFormat sourceFormat,
        CancellationToken ct)
    {
        try
        {
            var settings = await _settingsService.GetSettingsAsync(ct);
            if (string.IsNullOrWhiteSpace(settings.SelectedPrinterName))
            {
                return "No printer selected in Settings — labels were saved but not printed.";
            }

            var packages = record.Packages.Take(labelBytesByPackage.Count).ToList();
            var labels = labelBytesByPackage.Take(packages.Count).Select(bytes => (bytes, sourceFormat)).ToList();
            await _labelPrintService.PrintLabelsAsync(labels, settings.SelectedPrinterName!, settings.LabelPaperMode, BuildPrintDocumentName(record), ct);
            var printedAt = DateTimeOffset.UtcNow;
            foreach (var pkgRecord in packages)
            {
                pkgRecord.PrintedAt = printedAt;
            }

            return null;
        }
        catch (Exception ex)
        {
            return $"Shipment purchased, but printing failed: {ex.Message}";
        }
    }

    /// <summary>The name the print job shows in the Windows print queue (and "Print to PDF"'s default file name).</summary>
    private static string BuildPrintDocumentName(ShipmentRecord record) =>
        !string.IsNullOrWhiteSpace(record.PrintavoVisualId)
            ? $"Shipping labels #{record.PrintavoVisualId}"
            : $"Shipping labels {record.FirstTrackingNumber}".TrimEnd();

    public Task<(ShipmentRecord Record, string? Warning)> RetryPrintavoWriteBackAsync(ShipmentRecord record, CancellationToken ct = default) =>
        TrackAsync(() => RetryPrintavoWriteBackCoreAsync(record, ct));

    private async Task<(ShipmentRecord Record, string? Warning)> RetryPrintavoWriteBackCoreAsync(ShipmentRecord record, CancellationToken ct)
    {
        await RefreshSyncStateAsync(record, ct);
        if (!record.NeedsPrintavoWriteBack)
        {
            return (record, null);
        }

        var warning = await PerformPrintavoWriteBackAsync(record, ct);
        var saved = await _shipmentRepository.SaveAsync(record, ct);
        return (saved, warning);
    }

    /// <summary>
    /// Attempts every Printavo write-back step for a shipment (task, note,
    /// invoice fee), mutating PrintavoTaskId/CustomerNoteAppended/
    /// PrintavoFeeId on success. Each step is skipped if it already succeeded
    /// or doesn't apply (supports safe re-invocation from
    /// RetryPrintavoWriteBackAsync) and failures never throw — they're
    /// collected into the returned warning text instead, since no step
    /// should ever be able to make an already-purchased, already-printed
    /// shipment look like it failed. The steps are independent of each
    /// other, so they run concurrently; warnings still come out in a fixed
    /// order (task, note, fee).
    /// </summary>
    private async Task<string?> PerformPrintavoWriteBackAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.PrintavoOrderId))
        {
            // New Shipment, not linked to any order — nothing to write back to.
            return null;
        }

        // New-Shipment-screen shipments linked to an order: always a single
        // combined tracking+cost Task, never a customerNote append.
        var taskWarning = CreateShippingCostTaskAsync(record, ct);
        var noteWarning = record.UseCombinedTaskWriteBack
            ? Task.FromResult<string?>(null)
            : PrependTrackingNoteAsync(record, ct);
        var feeWarning = AddInvoiceFeeAsync(record, ct);
        await Task.WhenAll(taskWarning, noteWarning, feeWarning);

        var warnings = new[] { await taskWarning, await noteWarning, await feeWarning }.OfType<string>().ToList();
        return warnings.Count > 0 ? string.Join(" ", warnings) : null;
    }

    /// <summary>"Add Shipping Cost To Invoice": a single Shipping fee line on the order's invoice, priced at ship time (see ShippingFeeCalculator).</summary>
    private async Task<string?> AddInvoiceFeeAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (!record.NeedsInvoiceFee)
        {
            return null;
        }

        try
        {
            record.PrintavoFeeId = await _printavoClient.CreateInvoiceFeeAsync(
                record.PrintavoOrderId, "Shipping", record.InvoiceFeeAmount!.Value, ct);
            return null;
        }
        catch (Exception ex)
        {
            return $"Shipping fee not added to invoice: {ex.Message}";
        }
    }

    private async Task<string?> CreateShippingCostTaskAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(record.PrintavoTaskId))
        {
            return null;
        }

        // Expense substitute — Printavo's API has no expenseCreate mutation,
        // so own-account shipping cost is tracked as a Task instead. Not
        // needed for third-party-billed shipments since the shop isn't
        // paying for those. UseCombinedTaskWriteBack shipments (New Shipment
        // screen, linked to an order) always get the task regardless of who
        // pays, since it's the sole record of the tracking number too.
        if (!record.UseCombinedTaskWriteBack && record.BillingType != ShipmentBillingType.OwnAccount)
        {
            return null;
        }

        try
        {
            // Goes to the user (or the order's owner) picked in Settings >
            // Printavo Workflow — not to whichever Printavo login this PC's
            // Settings last ran Test Connection with, which varies by
            // workstation.
            var settings = await _settingsService.GetSettingsAsync(ct);
            var assigneeId = settings.ShippingCostTaskToOrderOwner
                ? await TryGetOrderOwnerIdAsync(record.PrintavoOrderId, ct)
                : settings.ShippingCostTaskAssigneeUserId;
            var taskName = BuildTaskName(record);
            record.PrintavoTaskId = await _printavoClient.CreateTaskAsync(
                taskName, DateTimeOffset.Now, assigneeId, record.PrintavoOrderId, ct);
            return null;
        }
        catch (Exception ex)
        {
            return $"Printavo task not created: {ex.Message}";
        }
    }

    /// <summary>Null if the order has no owner or the lookup fails — the task is still created, just unassigned, rather than lost.</summary>
    private async Task<string?> TryGetOrderOwnerIdAsync(string orderId, CancellationToken ct)
    {
        try
        {
            return await _printavoClient.GetOrderOwnerIdAsync(orderId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<string?> PrependTrackingNoteAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (record.CustomerNoteAppended)
        {
            return null;
        }

        try
        {
            // Printavo has no server-side append — read the current note
            // fresh right before writing so a concurrent edit elsewhere
            // isn't clobbered, then send the combined HTML back. Never reuse
            // the note the order screen loaded earlier: it could be stale,
            // and would drop tracking lines added since it was fetched.
            var currentNote = await _printavoClient.GetCustomerNoteAsync(record.PrintavoOrderId, ct);
            await _printavoClient.UpdateCustomerNoteAsync(record.PrintavoOrderId, TrackingNote.Prepend(currentNote, record), ct);
            record.CustomerNoteAppended = true;
            return null;
        }
        catch (Exception ex)
        {
            return $"Customer note not updated: {ex.Message}";
        }
    }

    private static string BuildTaskName(ShipmentRecord record)
    {
        var boxes = record.PackageCount == 1 ? "1 box" : $"{record.PackageCount} boxes";
        var cost = record.TotalCost is { } c ? c.ToString("C") : "cost n/a";
        var baseText = $"Shipped {record.ServiceLevelName}, {boxes}, {cost}";

        if (!record.UseCombinedTaskWriteBack)
        {
            return baseText;
        }

        // Printavo's Task type has no description/body field — only name —
        // so the New Shipment screen's combined write-back folds the
        // tracking number into this same line rather than a customerNote.
        var trackingText = record.FirstTrackingNumber ?? "n/a";
        return $"{baseText} — Tracking {trackingText}";
    }

    public Task<(ShipmentRecord Record, string? Warning)> VoidShipmentAsync(ShipmentRecord record, CancellationToken ct = default) =>
        TrackAsync(() => VoidShipmentCoreAsync(record, ct));

    private async Task<(ShipmentRecord Record, string? Warning)> VoidShipmentCoreAsync(ShipmentRecord record, CancellationToken ct)
    {
        await RefreshSyncStateAsync(record, ct);
        if (record.Status == ShipmentStatus.Voided)
        {
            return (record, null);
        }

        if (record.Carrier == ShipmentCarrier.FedEx)
        {
            if (string.IsNullOrWhiteSpace(record.FedExShipmentTransactionId))
            {
                throw new InvalidOperationException("This shipment record has no FedEx transaction id to void.");
            }

            await _fedExClient.VoidShipmentAsync(record.FedExShipmentTransactionId, ct);
        }
        else
        {
            if (string.IsNullOrWhiteSpace(record.UpsShipmentIdentificationNumber))
            {
                throw new InvalidOperationException("This shipment record has no UPS shipment identification number to void.");
            }

            await _upsClient.VoidShipmentAsync(record.UpsShipmentIdentificationNumber, ct);
        }

        record.Status = ShipmentStatus.Voided;
        record.VoidedAt = DateTimeOffset.UtcNow;

        // Saved before the Printavo cleanup: the carrier void can't be undone,
        // so it must be on record whatever happens next.
        await _shipmentRepository.SaveAsync(record, ct);

        // Likewise a cleanup failure must never look like the void itself
        // failed — it's reported alongside. The steps are independent.
        var noteWarning = RemoveTrackingNoteAsync(record, ct);
        var taskWarning = DeleteShippingCostTaskAsync(record, ct);
        var feeWarning = RemoveInvoiceFeeAsync(record, ct);
        await Task.WhenAll(noteWarning, taskWarning, feeWarning);
        await _shipmentRepository.SaveAsync(record, ct);

        var warnings = new[] { await noteWarning, await taskWarning, await feeWarning }.OfType<string>().ToList();
        return (record, warnings.Count > 0 ? $"The shipment was voided, but not everything came off the Printavo order. {string.Join(" ", warnings)}" : null);
    }

    private async Task<string?> RemoveTrackingNoteAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (!record.CustomerNoteAppended)
        {
            return null;
        }

        try
        {
            // Read fresh right before writing, same as PrependTrackingNoteAsync.
            var currentNote = await _printavoClient.GetCustomerNoteAsync(record.PrintavoOrderId, ct);
            switch (TrackingNote.TryRemove(currentNote, record, out var newNote))
            {
                case TrackingNote.RemovalResult.ChangedByHand:
                    return $"The customer note was edited by hand, so remove tracking number {record.FirstTrackingNumber} from it yourself.";
                case TrackingNote.RemovalResult.Removed:
                    await _printavoClient.UpdateCustomerNoteAsync(record.PrintavoOrderId, newNote, ct);
                    break;
            }

            record.CustomerNoteAppended = false;
            return null;
        }
        catch (Exception ex)
        {
            return $"Remove tracking number {record.FirstTrackingNumber} from the customer note yourself ({ex.Message}).";
        }
    }

    private async Task<string?> DeleteShippingCostTaskAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.PrintavoTaskId))
        {
            return null;
        }

        try
        {
            await _printavoClient.DeleteTaskAsync(record.PrintavoTaskId, ct);
            record.PrintavoTaskId = null;
            return null;
        }
        catch (Exception ex)
        {
            return $"Delete its shipping-cost task yourself if it's still there ({ex.Message}).";
        }
    }

    private async Task<string?> RemoveInvoiceFeeAsync(ShipmentRecord record, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(record.PrintavoFeeId))
        {
            return null;
        }

        try
        {
            await _printavoClient.DeleteFeeAsync(record.PrintavoFeeId, ct);
            record.PrintavoFeeId = null;
            return null;
        }
        catch (Exception ex)
        {
            return $"Remove its Shipping fee from the invoice yourself ({ex.Message}).";
        }
    }

    public async Task ReprintAsync(ShipmentRecord record, CancellationToken ct = default)
    {
        var settings = await _settingsService.GetSettingsAsync(ct);
        if (string.IsNullOrWhiteSpace(settings.SelectedPrinterName))
        {
            throw new InvalidOperationException("No printer selected in Settings.");
        }

        var labels = new List<(byte[] Bytes, LabelSourceFormat Format)>();
        foreach (var package in record.Packages)
        {
            if (string.IsNullOrWhiteSpace(package.LabelImagePath) || !File.Exists(package.LabelImagePath))
            {
                continue;
            }

            var bytes = await File.ReadAllBytesAsync(package.LabelImagePath, ct);
            labels.Add((bytes, SourceFormatForReprint(record.Carrier, package.LabelImagePath)));
        }

        if (labels.Count == 0)
        {
            throw new InvalidOperationException("The saved label file for this shipment is missing, so there's nothing to print.");
        }

        await _labelPrintService.PrintLabelsAsync(labels, settings.SelectedPrinterName!, settings.LabelPaperMode, BuildPrintDocumentName(record), ct);
    }

    /// <summary>Saves a purchased label for reprints; on failure returns null and adds a warning — the label is already paid for, so this can't be allowed to throw.</summary>
    private string? TrySaveLabel(byte[] bytes, string fileName, string extension, List<string> warnings)
    {
        try
        {
            return _labelPrintService.SaveLabelToFile(bytes, fileName, extension);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Couldn't save label file {FileName}.", fileName);
            warnings.Add($"A label couldn't be saved to disk, so it can't be reprinted later: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Derived from the saved label file's own extension rather than just
    /// the shipment's carrier — a FedEx shipment purchased before the
    /// PDF-label switch has a .png file on disk and must still be decoded
    /// as one, while a newer FedEx shipment has a .pdf file. UPS is always
    /// .gif regardless of when it was purchased.
    /// </summary>
    private static LabelSourceFormat SourceFormatForReprint(ShipmentCarrier carrier, string labelImagePath)
    {
        if (carrier == ShipmentCarrier.Ups)
        {
            return LabelSourceFormat.Gif;
        }

        return Path.GetExtension(labelImagePath).Equals(".png", StringComparison.OrdinalIgnoreCase)
            ? LabelSourceFormat.Png
            : LabelSourceFormat.Pdf;
    }

    private ShipmentRecord BuildShipmentRecord(ShipAndPrintInput input, UpsShipmentResult result, List<string> warnings)
    {
        var record = new ShipmentRecord
        {
            Carrier = ShipmentCarrier.Ups,
            PrintavoOrderId = input.PrintavoOrderId,
            PrintavoVisualId = input.PrintavoVisualId,
            ContractorId = input.ContractorId,

            ShipFromLabel = input.ShipFromLabel,
            ShipFromAttentionName = input.ShipFrom.AttentionName,
            ShipFromCompanyName = input.ShipFrom.Name,
            ShipFromAddress1 = input.ShipFrom.Address1,
            ShipFromAddress2 = input.ShipFrom.Address2,
            ShipFromCity = input.ShipFrom.City,
            ShipFromState = input.ShipFrom.State,
            ShipFromPostalCode = input.ShipFrom.PostalCode,
            ShipFromCountryCode = input.ShipFrom.CountryCode,

            ShipToLabel = input.ShipToLabel,
            ShipToAttentionName = input.ShipTo.AttentionName,
            ShipToCompanyName = input.ShipTo.Name,
            ShipToAddress1 = input.ShipTo.Address1,
            ShipToAddress2 = input.ShipTo.Address2,
            ShipToCity = input.ShipTo.City,
            ShipToState = input.ShipTo.State,
            ShipToPostalCode = input.ShipTo.PostalCode,
            ShipToCountryCode = input.ShipTo.CountryCode,

            BillingType = input.BillingType == UpsBillingType.ThirdParty ? ShipmentBillingType.ThirdParty : ShipmentBillingType.OwnAccount,
            BillingAccountLabel = input.BillingAccountLabel,
            BillingAccountNumber = input.BillingType == UpsBillingType.ThirdParty ? input.BillingAccountNumber : input.ShipperAccountNumber,
            BillingAccountPostalCode = input.BillingAccountPostalCode,

            ServiceLevelCode = input.ServiceCode,
            ServiceLevelName = input.ServiceDescription,
            PackageCount = input.Packages.Count,
            // The shop-origin Get Rates quote, never result.TotalCost: the
            // carrier rates the purchase from the label's ship-from (often a
            // contractor's address), but boxes always physically leave the
            // shop, so cost is always as if shipped from Default Ship-From.
            TotalCost = input.RatedCost,
            InvoiceFeeAmount = input.InvoiceFeeAmount,

            UpsShipmentIdentificationNumber = result.ShipmentIdentificationNumber,
            FirstTrackingNumber = result.Packages.Count > 0 ? result.Packages[0].TrackingNumber : null,

            ReferenceNumber1 = input.ReferenceNumber1,
            ReferenceNumber2 = input.ReferenceNumber2,
            HasMultipleShipToAddresses = input.HasMultipleShipToAddresses,
            QuantumViewEnabled = input.EnableQuantumView,
            QuantumViewPrimaryEmail = input.QuantumViewPrimaryEmail,
            QuantumViewSecondaryEmail = input.QuantumViewSecondaryEmail,
            Notes = input.Notes,
            UseCombinedTaskWriteBack = input.UseCombinedTaskWriteBack,

            Status = ShipmentStatus.Purchased,
            CreatedByWindowsUser = Environment.UserName
        };

        var index = 1;
        foreach (var (pkgResult, pkgInput) in result.Packages.Zip(input.Packages))
        {
            var labelPath = TrySaveLabel(
                pkgResult.LabelImageBytes,
                $"{result.ShipmentIdentificationNumber}_{index}_{pkgResult.TrackingNumber}",
                "gif",
                warnings);

            record.Packages.Add(new ShipmentPackage
            {
                PackageIndex = index,
                WeightLbs = pkgInput.WeightLbs,
                LengthIn = pkgInput.LengthIn,
                WidthIn = pkgInput.WidthIn,
                HeightIn = pkgInput.HeightIn,
                TrackingNumber = pkgResult.TrackingNumber,
                LabelImagePath = labelPath
            });
            index++;
        }

        return record;
    }

    private ShipmentRecord BuildShipmentRecord(FedExShipAndPrintInput input, FedExShipmentResult result, List<string> warnings)
    {
        var record = new ShipmentRecord
        {
            Carrier = ShipmentCarrier.FedEx,
            PrintavoOrderId = input.PrintavoOrderId,
            PrintavoVisualId = input.PrintavoVisualId,
            ContractorId = input.ContractorId,

            ShipFromLabel = input.ShipFromLabel,
            ShipFromAttentionName = input.ShipFrom.AttentionName,
            ShipFromCompanyName = input.ShipFrom.Name,
            ShipFromAddress1 = input.ShipFrom.Address1,
            ShipFromAddress2 = input.ShipFrom.Address2,
            ShipFromCity = input.ShipFrom.City,
            ShipFromState = input.ShipFrom.State,
            ShipFromPostalCode = input.ShipFrom.PostalCode,
            ShipFromCountryCode = input.ShipFrom.CountryCode,

            ShipToLabel = input.ShipToLabel,
            ShipToAttentionName = input.ShipTo.AttentionName,
            ShipToCompanyName = input.ShipTo.Name,
            ShipToAddress1 = input.ShipTo.Address1,
            ShipToAddress2 = input.ShipTo.Address2,
            ShipToCity = input.ShipTo.City,
            ShipToState = input.ShipTo.State,
            ShipToPostalCode = input.ShipTo.PostalCode,
            ShipToCountryCode = input.ShipTo.CountryCode,

            BillingType = input.BillingType == FedExBillingType.ThirdParty ? ShipmentBillingType.ThirdParty : ShipmentBillingType.OwnAccount,
            BillingAccountLabel = input.BillingAccountLabel,
            BillingAccountNumber = input.BillingType == FedExBillingType.ThirdParty ? input.BillingAccountNumber : input.ShipperAccountNumber,
            BillingAccountPostalCode = input.BillingAccountPostalCode,

            ServiceLevelCode = input.ServiceType,
            ServiceLevelName = input.ServiceDescription,
            PackageCount = input.Packages.Count,
            // Shop-origin Get Rates quote, never result.TotalCost — see the UPS overload.
            TotalCost = input.RatedCost,
            InvoiceFeeAmount = input.InvoiceFeeAmount,

            FedExShipmentTransactionId = result.TransactionId,
            FirstTrackingNumber = result.Packages.Count > 0 ? result.Packages[0].TrackingNumber : null,

            ReferenceNumber1 = input.ReferenceNumber1,
            ReferenceNumber2 = input.ReferenceNumber2,
            HasMultipleShipToAddresses = input.HasMultipleShipToAddresses,
            Notes = input.Notes,
            UseCombinedTaskWriteBack = input.UseCombinedTaskWriteBack,

            Status = ShipmentStatus.Purchased,
            CreatedByWindowsUser = Environment.UserName
        };

        var index = 1;
        foreach (var (pkgResult, pkgInput) in result.Packages.Zip(input.Packages))
        {
            var labelPath = TrySaveLabel(
                pkgResult.LabelImageBytes,
                $"{result.TransactionId}_{index}_{pkgResult.TrackingNumber}",
                "pdf",
                warnings);

            record.Packages.Add(new ShipmentPackage
            {
                PackageIndex = index,
                WeightLbs = pkgInput.WeightLbs,
                LengthIn = pkgInput.LengthIn,
                WidthIn = pkgInput.WidthIn,
                HeightIn = pkgInput.HeightIn,
                TrackingNumber = pkgResult.TrackingNumber,
                LabelImagePath = labelPath
            });
            index++;
        }

        return record;
    }
}
