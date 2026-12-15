namespace PrintavoShipper.App.Services;

/// <summary>A GitHub release newer than the running app. Sha256 is GitHub's own digest of the exe, as lowercase hex.</summary>
public record AvailableUpdate(Version Version, string WhatsNew, string ReleasePageUrl, string DownloadUrl, string Sha256);

public interface IUpdateService
{
    /// <summary>The running app's version, always three parts (1.1.0).</summary>
    Version CurrentVersion { get; }

    /// <summary>The newest published release if it's newer than this app, else null. Throws if GitHub can't be reached.</summary>
    Task<AvailableUpdate?> CheckAsync(CancellationToken ct = default);

    /// <summary>Whether this copy can replace its own exe: a published single-file exe, in a folder this Windows user can write to.</summary>
    bool CanInstall();

    /// <summary>Downloads the release's exe and verifies it. Returns its path, or throws without leaving a usable file behind.</summary>
    Task<string> DownloadAsync(AvailableUpdate update, IProgress<double> percent, CancellationToken ct = default);

    /// <summary>Starts the downloaded exe in installer mode (see UpdateInstaller). The app must shut down right after.</summary>
    void StartInstaller(string downloadedExePath);
}
