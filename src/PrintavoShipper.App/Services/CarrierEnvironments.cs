using System.ComponentModel;

namespace PrintavoShipper.App.Services;

/// <summary>
/// Whether each carrier is set to its test environment, for the warning on
/// shipment cards. Set by ShopSettingsCache. Bound as a static path, so cards
/// that are already open (New Shipment keeps its cards) follow a change in
/// Settings — which applies to their next label too.
/// </summary>
public static class CarrierEnvironments
{
    private static bool _isUpsTest;
    private static bool _isFedExTest;

    /// <summary>The name WPF looks for to track static properties.</summary>
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;

    public static bool IsUpsTest
    {
        get => _isUpsTest;
        set
        {
            _isUpsTest = value;
            StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(nameof(IsUpsTest)));
        }
    }

    public static bool IsFedExTest
    {
        get => _isFedExTest;
        set
        {
            _isFedExTest = value;
            StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(nameof(IsFedExTest)));
        }
    }
}
