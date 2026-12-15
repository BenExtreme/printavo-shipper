using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PrintavoShipper.App.Services;
using PrintavoShipper.Core.Interfaces;

namespace PrintavoShipper.App.ViewModels;

/// <summary>
/// The "new version available" banner across the top of the window, and
/// Settings' "Check Now". One instance, shared by both. Nothing here ever
/// interrupts staff: a failed background check is only logged, and the app
/// restarts only after they say so and never in the middle of a shipment.
/// </summary>
public partial class UpdateViewModel : ObservableObject
{
    /// <summary>Workstations often stay open for days, so checking only at startup isn't enough.</summary>
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(12);

    private readonly IUpdateService _updateService;
    private readonly ISettingsService _settingsService;
    private readonly IShippingWorkflowService _workflowService;
    private readonly IDialogService _dialogService;
    private readonly INavigationService _navigationService;
    private readonly ILogger<UpdateViewModel> _logger;
    private DispatcherTimer? _timer;

    /// <summary>The verified download for Available, once there is one — so declining the restart doesn't mean downloading again.</summary>
    private string? _downloadedPath;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerTitle))]
    [NotifyPropertyChangedFor(nameof(WhatsNew))]
    private AvailableUpdate? available;

    [ObservableProperty]
    private bool isBannerVisible;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateNowCommand))]
    [NotifyCanExecuteChangedFor(nameof(LaterCommand))]
    [NotifyCanExecuteChangedFor(nameof(SkipVersionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CheckNowCommand))]
    private bool isBusy;

    [ObservableProperty]
    private bool isDownloading;

    [ObservableProperty]
    private double downloadPercent;

    [ObservableProperty]
    private string updateButtonText = "Update Now";

    /// <summary>Problem or progress text inside the banner.</summary>
    [ObservableProperty]
    private string? bannerMessage;

    /// <summary>Result of "Check Now", shown on the Settings screen.</summary>
    [ObservableProperty]
    private string? checkResult;

    public string CurrentVersionText { get; }

    public string BannerTitle => Available is null ? string.Empty : $"Printavo Shipper {Available.Version} is available";

    public string WhatsNew => Available?.WhatsNew ?? string.Empty;

    public UpdateViewModel(
        IUpdateService updateService,
        ISettingsService settingsService,
        IShippingWorkflowService workflowService,
        IDialogService dialogService,
        INavigationService navigationService,
        ILogger<UpdateViewModel> logger)
    {
        _updateService = updateService;
        _settingsService = settingsService;
        _workflowService = workflowService;
        _dialogService = dialogService;
        _navigationService = navigationService;
        _logger = logger;
        CurrentVersionText = $"Version {updateService.CurrentVersion}";
    }

    /// <summary>First check now, then one every CheckInterval. Called once, after the main window is up.</summary>
    public void StartChecking()
    {
        _timer = new DispatcherTimer { Interval = CheckInterval };
        _timer.Tick += (_, _) => _ = CheckInBackgroundAsync();
        _timer.Start();
        _ = CheckInBackgroundAsync();
    }

    private async Task CheckInBackgroundAsync()
    {
        if (IsBusy)
        {
            return;
        }

        try
        {
            var settings = await _settingsService.GetSettingsAsync();
            if (!settings.CheckForUpdates)
            {
                return;
            }

            var update = await _updateService.CheckAsync();
            // IsBusy again: Update Now or Check Now may have been clicked meanwhile.
            if (!IsBusy && update is not null && update.Version.ToString() != settings.SkippedUpdateVersion)
            {
                Offer(update);
            }
        }
        catch (Exception ex)
        {
            // Offline, GitHub down, rate-limited... the next check will do.
            _logger.LogInformation(ex, "Update check failed");
        }
    }

    private void Offer(AvailableUpdate update)
    {
        if (update != Available)
        {
            _downloadedPath = null;
            UpdateButtonText = "Update Now";
            BannerMessage = null;
            Available = update;
        }

        IsBannerVisible = true;
    }

    private bool IsIdle() => !IsBusy;

    /// <summary>Settings' manual check — offers a skipped version too, since asking is a change of mind.</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task CheckNowAsync()
    {
        IsBusy = true;
        CheckResult = "Checking...";
        try
        {
            var update = await _updateService.CheckAsync();
            if (update is null)
            {
                CheckResult = "You have the newest version.";
            }
            else
            {
                Offer(update);
                CheckResult = $"Version {update.Version} is available — see the top of the window.";
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Manual update check failed");
            CheckResult = $"Couldn't check for updates: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task UpdateNowAsync()
    {
        if (Available is not { } update)
        {
            return;
        }

        if (!_updateService.CanInstall())
        {
            BannerMessage = "This copy can't replace itself (its folder is read-only, or it's a development build). Download the new version from the page that just opened and replace the app file with it.";
            OpenReleasePage();
            return;
        }

        IsBusy = true;
        BannerMessage = null;
        try
        {
            if (_downloadedPath is null)
            {
                // Staff can keep working while this runs — the restart is asked about afterwards.
                DownloadPercent = 0;
                IsDownloading = true;
                _downloadedPath = await _updateService.DownloadAsync(update, new Progress<double>(p => DownloadPercent = p));
                IsDownloading = false;
                UpdateButtonText = "Restart to Update";
            }

            if (!await _dialogService.ConfirmAsync(
                "Restart to Update",
                $"Version {update.Version} is ready. Printavo Shipper will close and reopen, which takes a few seconds. Anything entered on a shipment you haven't shipped yet will be lost.\n\nRestart now?"))
            {
                return;
            }

            // Shutdown() below can't be cancelled by the window, so unsaved settings are asked about here.
            if (!await _navigationService.ConfirmLeaveAsync())
            {
                return;
            }

            if (_workflowService.IsShipmentInProgress)
            {
                BannerMessage = "A shipment is still being processed. Wait for it to finish, then click Restart to Update.";
                return;
            }

            _updateService.StartInstaller(_downloadedPath);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Update to {Version} failed", update.Version);
            _downloadedPath = null;
            UpdateButtonText = "Update Now";
            BannerMessage = $"The update didn't work: {ex.Message} You can try again, or download it from the release page.";
        }
        finally
        {
            IsDownloading = false;
            IsBusy = false;
        }
    }

    /// <summary>Hides the banner until the next check (or restart).</summary>
    [RelayCommand(CanExecute = nameof(IsIdle))]
    private void Later() => IsBannerVisible = false;

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task SkipVersionAsync()
    {
        if (Available is null)
        {
            return;
        }

        IsBannerVisible = false;
        var settings = await _settingsService.GetSettingsAsync();
        settings.SkippedUpdateVersion = Available.Version.ToString();
        await _settingsService.SaveAsync(settings, null, null, null);
    }

    [RelayCommand]
    private void OpenReleasePage()
    {
        if (Available is not null)
        {
            Process.Start(new ProcessStartInfo(Available.ReleasePageUrl) { UseShellExecute = true });
        }
    }
}
