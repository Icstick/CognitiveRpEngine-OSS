using System.Diagnostics;

namespace CognitiveRp.Workbench.Security;

/// <summary>
/// Optional --webview2 launcher invoking installed Microsoft Edge in frameless app mode
/// without requiring any Microsoft.Web.WebView2 NuGet package.
/// </summary>
public static class WebView2Launcher
{
    public static Process? TryLaunch(Uri appUrl, out string? errorMessage)
    {
        errorMessage = null;
        string? edgePath = FindEdgeExecutable();
        if (edgePath is null)
        {
            errorMessage = "msedge.exe not found in standard Windows locations.";
            return null;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }
        string userDataDir = Path.Combine(localAppData, "CognitiveRpEngine", "WebView2");
        Directory.CreateDirectory(userDataDir);

        var psi = new ProcessStartInfo
        {
            FileName = edgePath,
            UseShellExecute = false,
            CreateNoWindow = false
        };
        psi.ArgumentList.Add($"--app={appUrl}");
        psi.ArgumentList.Add($"--user-data-dir={userDataDir}");

        try
        {
            return Process.Start(psi);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return null;
        }
    }

    public static string? FindEdgeExecutable()
    {
        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Edge", "Application", "msedge.exe")
        ];

        foreach (string path in candidates)
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }
}
