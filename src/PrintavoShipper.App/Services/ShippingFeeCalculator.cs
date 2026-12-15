namespace PrintavoShipper.App.Services;

/// <summary>Which carrier rate "Add Shipping Cost To Invoice" bases the invoice's Shipping fee on.</summary>
public enum ShippingFeeRateBasis
{
    Negotiated = 0,
    Published = 1
}

/// <summary>
/// The shop's rule for what a customer is charged for shipping: the
/// negotiated rate plus the markup set in Settings > Shipping Defaults, or
/// the carrier's published rate — except when the published rate isn't
/// actually higher than the negotiated one (no discount on that quote), which
/// falls back to the same negotiated + markup.
/// </summary>
public static class ShippingFeeCalculator
{
    /// <summary>Loaded from AppSettings.ShippingFeeMarkupPercent by ShopSettingsCache.</summary>
    public static decimal MarkupPercent { get; set; }

    public static decimal Calculate(decimal negotiated, decimal? published, ShippingFeeRateBasis basis)
    {
        if (basis == ShippingFeeRateBasis.Published && published is { } p && p > negotiated)
        {
            return p;
        }

        return Math.Round(negotiated * (1 + MarkupPercent / 100m), 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Whether Calculate would charge the published rate as-is (vs. the negotiated + markup fallback).</summary>
    public static bool UsesPublishedRate(decimal negotiated, decimal? published, ShippingFeeRateBasis basis) =>
        basis == ShippingFeeRateBasis.Published && published is { } p && p > negotiated;

    /// <summary>What the fee would be and how it's worked out, for a shipment card. Null negotiated = no current quote.</summary>
    public static string Describe(decimal? negotiated, decimal? published, ShippingFeeRateBasis basis)
    {
        if (negotiated is not { } cost)
        {
            return "Get Rates to see the fee.";
        }

        var fee = Calculate(cost, published, basis);
        if (UsesPublishedRate(cost, published, basis))
        {
            return $"Invoice fee: {fee:C} (published rate)";
        }

        var noDiscountNote = basis == ShippingFeeRateBasis.Published ? "; published rate is no higher" : string.Empty;
        var markup = MarkupPercent == 0 ? string.Empty : $" + {MarkupPercent:0.##}%";
        return $"Invoice fee: {fee:C} (negotiated {cost:C}{markup}{noDiscountNote})";
    }
}
