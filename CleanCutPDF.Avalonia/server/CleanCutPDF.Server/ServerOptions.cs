namespace CleanCutPDF.Server;

/// <summary>The "CleanCut" section of appsettings.json (or CleanCut__Name environment variables).</summary>
public sealed class ServerOptions
{
    /// <summary>Requests, feedback, attachments, the audit log, and the admin password hash. Blank = ~/.cleancutpdf-server.</summary>
    public string DataDirectory { get; set; } = "";

    /// <summary>True when an HTTPS reverse proxy on this computer passes requests on (its X-Forwarded headers are then used).</summary>
    public bool BehindProxy { get; set; }

    /// <summary>
    /// The admin page answers only in a browser on the server's own computer. Visitors through the public address
    /// can hand in requests and feedback but never reach the sign-in.
    /// </summary>
    public bool AdminOnThisComputerOnly { get; set; } = true;

    /// <summary>"File" (a local licenses.json, for trying things out) or "GitHub" (the real list).</summary>
    public string Publisher { get; set; } = "File";

    public GitHubOptions GitHub { get; set; } = new();

    public int SubmissionsPerHour { get; set; } = 20;
    public int StatusChecksPerMinute { get; set; } = 60;
    public int LoginAttempts { get; set; } = 5;
    public int MaxPendingRequests { get; set; } = 500;
    public int MaxFeedback { get; set; } = 2000;
    public long MaxAttachmentStorageBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    public string Folder => Path.GetFullPath(string.IsNullOrWhiteSpace(DataDirectory)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cleancutpdf-server")
        : DataDirectory);
}

public sealed class GitHubOptions
{
    /// <summary>The token is only ever read from this environment variable, never from a settings file.</summary>
    public const string TokenVariable = "CLEANCUT_GITHUB_TOKEN";

    public string Repository { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Path { get; set; } = "licenses.json";
}
