namespace PrintavoShipper.App.Services;

/// <summary>The question asked before voiding, the same wherever Void is offered.</summary>
public static class VoidConfirmation
{
    public const string Message =
        "Void this shipment? This cannot be undone.\n\nIts tracking number, shipping-cost task and Shipping fee are also removed from the Printavo order.";
}
