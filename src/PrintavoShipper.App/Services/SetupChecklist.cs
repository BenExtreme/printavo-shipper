using PrintavoShipper.App.ViewModels;
using PrintavoShipper.Core.Models;

namespace PrintavoShipper.App.Services;

/// <summary>Something a new shop still has to fill in, and the Settings tab it's on.</summary>
public record SetupStep(string Title, string Detail, SettingsTab Tab);

/// <summary>What's still missing before this copy of the app can ship — listed on the Orders screen until nothing is.</summary>
public static class SetupChecklist
{
    public static bool IsPrintavoConnected(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.PrintavoEmail) && settings.PrintavoApiTokenProtected is { Length: > 0 };

    /// <summary>Only the default carrier is checked — plenty of shops never use the other one.</summary>
    public static IReadOnlyList<SetupStep> GetMissing(AppSettings settings, bool hasOwnUpsAccount, bool hasOwnFedExAccount)
    {
        var steps = new List<SetupStep>();
        if (!IsPrintavoConnected(settings))
        {
            steps.Add(new SetupStep("Connect Printavo", "Account email and API token, so your orders show up here.", SettingsTab.Printavo));
        }

        if (settings.DefaultCarrier == ShipmentCarrier.FedEx)
        {
            if (settings.FedExClientIdProtected is not { Length: > 0 } || settings.FedExClientSecretProtected is not { Length: > 0 }
                || string.IsNullOrWhiteSpace(settings.FedExAccountNumber))
            {
                steps.Add(new SetupStep("Connect FedEx", "Client ID, Client Secret and account number. Ship with UPS instead? Change the default carrier on the Printavo tab.", SettingsTab.FedEx));
            }

            if (!hasOwnFedExAccount)
            {
                steps.Add(new SetupStep("Add your FedEx account", "Under Our FedEx Accounts. FedEx needs it as the shipper on every label.", SettingsTab.FedEx));
            }
        }
        else
        {
            if (settings.UpsClientIdProtected is not { Length: > 0 } || settings.UpsClientSecretProtected is not { Length: > 0 })
            {
                steps.Add(new SetupStep("Connect UPS", "Client ID and Client Secret. Ship with FedEx instead? Change the default carrier on the Printavo tab.", SettingsTab.Ups));
            }

            if (!hasOwnUpsAccount)
            {
                steps.Add(new SetupStep("Add your UPS account", "Under Our UPS Accounts. UPS needs it as the shipper on every label.", SettingsTab.Ups));
            }
        }

        if (string.IsNullOrWhiteSpace(settings.DefaultShipFromCompanyName) || string.IsNullOrWhiteSpace(settings.DefaultShipFromAddress1)
            || string.IsNullOrWhiteSpace(settings.DefaultShipFromCity) || string.IsNullOrWhiteSpace(settings.DefaultShipFromState)
            || string.IsNullOrWhiteSpace(settings.DefaultShipFromPostalCode))
        {
            steps.Add(new SetupStep("Enter your ship-from address", "Company name, address, city, state and postal code.", SettingsTab.Shipping));
        }

        if (string.IsNullOrWhiteSpace(settings.SelectedPrinterName))
        {
            steps.Add(new SetupStep("Pick the label printer", "Then print a test label to check it.", SettingsTab.Printing));
        }

        return steps;
    }
}
