using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PrintavoShipper.Core.Data;

namespace PrintavoShipper.App.Services;

/// <summary>
/// Finds and downloads newer releases of this app from its public GitHub
/// repository. No login and no shop details are sent — just a generic app
/// name, which GitHub's API requires of every caller.
/// </summary>
public partial class UpdateService : IUpdateService
{
    private const string LatestReleaseUrl = "https://api.github.com/repos/BenExtreme/printavo-shipper/releases/latest";
    private const string DownloadUrlPrefix = "https://github.com/BenExtreme/printavo-shipper/releases/download/";

    /// <summary>Give up on a download that has received nothing for this long.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _httpClient;

    public UpdateService(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PrintavoShipper");
    }

    public Version CurrentVersion { get; } = ThreePart(typeof(UpdateService).Assembly.GetName().Version ?? new Version(0, 0, 0));

    public async Task<AvailableUpdate?> CheckAsync(CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await _httpClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();

        var update = ParseRelease(await response.Content.ReadAsStringAsync(ct));
        return update is not null && update.Version > CurrentVersion ? update : null;
    }

    /// <summary>Null if the release isn't something this app can offer: a tag that isn't a version, or no exe with a GitHub digest attached.</summary>
    public static AvailableUpdate? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var releasePageUrl = root.GetProperty("html_url").GetString() ?? string.Empty;

        if (!releasePageUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
            || !Version.TryParse(root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V'), out var version))
        {
            return null;
        }

        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            var url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
            var digest = asset.TryGetProperty("digest", out var d) ? d.GetString() : null;
            if (url.StartsWith(DownloadUrlPrefix, StringComparison.OrdinalIgnoreCase)
                && url.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && digest?.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == true)
            {
                return new AvailableUpdate(
                    ThreePart(version),
                    ExtractWhatsNew(root.GetProperty("body").GetString() ?? string.Empty),
                    releasePageUrl,
                    url,
                    digest["sha256:".Length..].ToLowerInvariant());
            }
        }

        return null;
    }

    /// <summary>
    /// The "What's new" section of the release notes as plain text. Stops at
    /// the next heading or the standard "Download ..." paragraph, which is
    /// for people on the release page. Notes without that section are shown whole.
    /// </summary>
    public static string ExtractWhatsNew(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.StartsWith('#') && l.Contains("What's new", StringComparison.OrdinalIgnoreCase));
        var section = start < 0
            ? lines
            : lines.Skip(start + 1).TakeWhile(l => !l.StartsWith('#') && !l.StartsWith("**Download", StringComparison.OrdinalIgnoreCase));

        var text = string.Join("\n", section.Select(l => ListMarker().Replace(l.TrimStart('#', ' '), "• ")));
        text = MarkdownLink().Replace(text, "$1");
        return text.Replace("**", string.Empty).Replace("`", string.Empty).Trim();
    }

    [GeneratedRegex(@"^[-*] ")]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"\[([^\]]+)\]\([^)]+\)")]
    private static partial Regex MarkdownLink();

    public bool CanInstall()
    {
        // A dev build is an exe plus loose dlls; swapping just the exe would break it.
        if (Environment.ProcessPath is not { } exePath
            || File.Exists(Path.Combine(AppContext.BaseDirectory, "PrintavoShipper.App.dll")))
        {
            return false;
        }

        try
        {
            var probe = Path.Combine(Path.GetDirectoryName(exePath)!, $".update-check-{Guid.NewGuid():N}.tmp");
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public async Task<string> DownloadAsync(AvailableUpdate update, IProgress<double> percent, CancellationToken ct = default)
    {
        var finalPath = Path.Combine(DbPathProvider.GetUpdatesFolder(), $"Printavo-Shipper-{update.Version}.exe");
        var partialPath = finalPath + ".part";
        try
        {
            string actualHash;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(StallTimeout);
                try
                {
                    actualHash = await DownloadToFileAsync(update.DownloadUrl, partialPath, percent, stall, stall.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException("The download stopped responding.");
                }
            }

            if (actualHash != update.Sha256)
            {
                throw new InvalidDataException("The downloaded file doesn't match the one published on GitHub.");
            }

            // Also stops an endless loop: an exe released under a newer tag
            // than its own version would offer the same update again forever.
            var info = FileVersionInfo.GetVersionInfo(partialPath);
            var fileVersion = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            if (fileVersion != update.Version)
            {
                throw new InvalidDataException($"The downloaded file is version {fileVersion}, not {update.Version}.");
            }

            File.Move(partialPath, finalPath, overwrite: true);
            return finalPath;
        }
        finally
        {
            File.Delete(partialPath);
        }
    }

    private async Task<string> DownloadToFileAsync(string url, string path, IProgress<double> percent, CancellationTokenSource stall, CancellationToken ct)
    {
        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var total = response.Content.Headers.ContentLength;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = File.Create(path);

        var buffer = new byte[128 * 1024];
        long received = 0;
        var lastReported = -1;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            stall.CancelAfter(StallTimeout);
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            received += read;
            if (total is > 0 && (int)(received * 100 / total.Value) is var whole && whole != lastReported)
            {
                lastReported = whole;
                percent.Report(whole);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public void StartInstaller(string downloadedExePath) =>
        Process.Start(UpdateInstaller.CreateStartInfo(downloadedExePath, Environment.ProcessPath!, Environment.ProcessId))?.Dispose();

    /// <summary>Drops the unused 4th part so "1.1.0.0" (assembly) and "1.1.0" (tag) compare equal.</summary>
    private static Version ThreePart(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
