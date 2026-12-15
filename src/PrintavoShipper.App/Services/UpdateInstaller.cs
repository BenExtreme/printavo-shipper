using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using PrintavoShipper.Core.Data;
using Serilog;

namespace PrintavoShipper.App.Services;

/// <summary>
/// The second half of an update, run by the *downloaded* exe: the old app
/// starts it with "--apply-update" and closes, then this waits for the old
/// app to exit, puts itself in the old exe's place and starts it.
///
/// The old app can't do this itself — a single-file exe keeps reading its
/// own file while it runs, so it must be closed before the file changes.
/// Never touches the database: the updated app upgrades that on its own start.
/// </summary>
public static class UpdateInstaller
{
    private const string Argument = "--apply-update";
    private const string PreviousExeName = "previous.exe";
    private static readonly TimeSpan OldAppExitTimeout = TimeSpan.FromSeconds(60);
    private const int ReplaceAttempts = 20;

    public static ProcessStartInfo CreateStartInfo(string downloadedExePath, string exeToReplace, int oldProcessId)
    {
        var startInfo = new ProcessStartInfo(downloadedExePath) { UseShellExecute = false };
        startInfo.ArgumentList.Add(Argument);
        startInfo.ArgumentList.Add(exeToReplace);
        startInfo.ArgumentList.Add(oldProcessId.ToString());
        return startInfo;
    }

    public static bool TryParseArguments(string[] args, out string exeToReplace, out int oldProcessId)
    {
        exeToReplace = string.Empty;
        oldProcessId = 0;
        if (args.Length != 3 || args[0] != Argument || !int.TryParse(args[2], out oldProcessId))
        {
            return false;
        }

        exeToReplace = args[1];
        return true;
    }

    /// <summary>Replaces the old exe with newExePath (normally this very process's own exe). On failure the old exe is left untouched and the reason is returned.</summary>
    public static string? Replace(string newExePath, string exeToReplace, int oldProcessId)
    {
        var incomingPath = exeToReplace + ".new";
        try
        {
            if (!WaitForExit(oldProcessId))
            {
                return "The previous version didn't close.";
            }

            KeepPreviousExe(exeToReplace);

            // Copied next to the target first, then moved over it in one step:
            // running out of disk space halfway can't leave a broken exe.
            File.Copy(newExePath, incomingPath, overwrite: true);
            MoveWithRetries(incomingPath, exeToReplace);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(ex, "Couldn't replace {Exe} with the update", exeToReplace);
            TryDelete(incomingPath);
            return $"The app file couldn't be replaced. If Printavo Shipper is open in another window or by another Windows user, close it and try again. ({ex.Message})";
        }
    }

    public static void StartApp(string exePath) =>
        Process.Start(new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(exePath)!
        })?.Dispose();

    /// <summary>Removes finished downloads (80+ MB each). Best-effort: the installer may still be closing, in which case the next start gets it.</summary>
    public static void CleanUp()
    {
        foreach (var file in Directory.GetFiles(DbPathProvider.GetUpdatesFolder()))
        {
            if (Path.GetFileName(file) != PreviousExeName)
            {
                TryDelete(file);
            }
        }
    }

    private static bool WaitForExit(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.WaitForExit(OldAppExitTimeout);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            // Already gone.
            return true;
        }
    }

    /// <summary>One copy of the replaced exe, in case a new version has to be rolled back by hand. Not worth failing the update over.</summary>
    private static void KeepPreviousExe(string exePath)
    {
        try
        {
            File.Copy(exePath, Path.Combine(DbPathProvider.GetUpdatesFolder(), PreviousExeName), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Couldn't keep a copy of the previous exe");
        }
    }

    /// <summary>Windows and antivirus can hold a just-closed exe for a few seconds.</summary>
    private static void MoveWithRetries(string from, string to)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(from, to, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < ReplaceAttempts && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Information("Couldn't delete {Path} yet: {Reason}", path, ex.Message);
        }
    }
}
