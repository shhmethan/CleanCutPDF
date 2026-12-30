using System.Reflection;

namespace CleanCutPDF.Core;

/// <summary>Version and naming information shared by the UI and services.</summary>
public static class AppInfo
{
    public const string ProductName = "CleanCutPDF";

    /// <summary>major.minor.patch, from InformationalVersion in Directory.Build.props.</summary>
    public static string Version { get; } =
        typeof(AppInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0]
        ?? "0.0.0";
}
