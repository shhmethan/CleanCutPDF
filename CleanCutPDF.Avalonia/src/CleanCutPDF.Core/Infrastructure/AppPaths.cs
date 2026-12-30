namespace CleanCutPDF.Core.Infrastructure;

/// <summary>
/// Locations of user data. The new application deliberately uses its own
/// folder so it can never modify the working Python app's ~/.cleancutpdf data.
/// </summary>
public sealed class AppPaths
{
    public AppPaths(string? dataDirectory = null, string? legacyDataDirectory = null)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        DataDirectory = dataDirectory ?? Path.Combine(home, ".cleancutpdf-next");
        LegacyDataDirectory = legacyDataDirectory ?? Path.Combine(home, ".cleancutpdf");
    }

    public string DataDirectory { get; }

    /// <summary>The Python application's data folder. Read-only for this app.</summary>
    public string LegacyDataDirectory { get; }

    public string SettingsFile => Path.Combine(DataDirectory, "settings.json");
    public string CrashLogFile => Path.Combine(DataDirectory, "crash.log");
    public string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public string WorkspacesFile => Path.Combine(DataDirectory, "workspaces.json");
    public string SessionsFile => Path.Combine(DataDirectory, "sessions.json");
    public string ExportHistoryFile => Path.Combine(DataDirectory, "export-history.log");
    public string LicenseFile => Path.Combine(DataDirectory, "license.json");
    /// <summary>A license request that is waiting for an answer, with the key that opens the answer.</summary>
    public string LicenseRequestFile => Path.Combine(DataDirectory, "license-request.json");
    /// <summary>Feedback that waits for the server to be online.</summary>
    public string OutboxDirectory => Path.Combine(DataDirectory, "outbox");
    /// <summary>Answers to feedback, with the secret that collects them.</summary>
    public string FeedbackRepliesFile => Path.Combine(DataDirectory, "feedback-replies.json");
    public string UpdateCacheFile => Path.Combine(DataDirectory, "update-cache.json");

    /// <summary>The 1.x license file. Read once to carry an existing activation forward; never written.</summary>
    public string LegacyLicenseFile => Path.Combine(LegacyDataDirectory, "license.json");

    public void EnsureCreated() => Directory.CreateDirectory(DataDirectory);
}
