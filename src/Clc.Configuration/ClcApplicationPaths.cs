using System.Text;

namespace Clc.Configuration;

/// <summary>The conventional application data and configuration paths on this machine.</summary>
public sealed class ClcApplicationPaths
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly HashSet<string> WindowsReservedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"
    };

    private ClcApplicationPaths(string parent, string applicationDirectoryName, string? applicationId)
    {
        ApplicationId = applicationId;
        ApplicationDirectoryName = applicationDirectoryName;
        ApplicationDataDirectory = Path.Combine(parent, applicationDirectoryName);
        CanonicalApplicationDataDirectory = applicationId is null ? null : Path.Combine(parent, applicationId);
        ConfigurationDirectory = Path.Combine(ApplicationDataDirectory, "Config");
        ConfigurationFilePath = Path.Combine(ConfigurationDirectory, "application.json");
        LogsDirectory = Path.Combine(ApplicationDataDirectory, "Logs");
        KeysDirectory = Path.Combine(ApplicationDataDirectory, "Keys");
    }

    /// <summary>The standard application ID, or null for a legacy directory name.</summary>
    public string? ApplicationId { get; }

    /// <summary>The standard root before any deployment override, or null for a legacy directory name.</summary>
    public string? CanonicalApplicationDataDirectory { get; }

    /// <summary>The effective storage directory segment, including any deployment override.</summary>
    public string ApplicationDirectoryName { get; }

    /// <summary>The application's data directory beneath OS CommonApplicationData, not its executable directory.</summary>
    public string ApplicationDataDirectory { get; }

    /// <summary>The application's conventional Config directory.</summary>
    public string ConfigurationDirectory { get; }

    /// <summary>The application's conventional application.json file path.</summary>
    public string ConfigurationFilePath { get; }

    /// <summary>The conventional Logs directory under the effective application root. No directory is created.</summary>
    public string LogsDirectory { get; }

    /// <summary>The conventional Keys directory under the effective application root. No directory is created.</summary>
    public string KeysDirectory { get; }

    /// <summary>Resolves the standard application paths including the optional deployment-local appsettings.json override.</summary>
    /// <remarks>Does not read operational configuration or provision any directories.</remarks>
    public static ClcApplicationPaths Resolve(ClcApplication application) =>
        ApplicationDirectoryResolver.Resolve(application);

    /// <summary>Resolves absolute paths without reading configuration or creating files or directories.</summary>
    /// <param name="applicationDirectoryName">One portable Unicode directory name of at most 255 UTF-8 bytes beneath OS CommonApplicationData.</param>
    /// <remarks>Resolution does not check existence, access permissions, or deployment readiness.</remarks>
    public static ClcApplicationPaths Resolve(string applicationDirectoryName) =>
        Create(applicationDirectoryName, null, null);

    private static string GetCommonApplicationData()
    {
        var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData) || !Path.IsPathFullyQualified(programData))
        {
            throw new InvalidOperationException("The operating-system ProgramData directory is unavailable.");
        }

        return programData;
    }

    // For isolated path tests only; production has no root override.
    internal static ClcApplicationPaths Resolve(string applicationDirectoryName, string programDataRoot) =>
        Create(applicationDirectoryName, programDataRoot, null);

    internal static ClcApplicationPaths Create(string applicationDirectoryName, string? programDataRoot, ClcApplication? application)
    {
        ValidateApplicationDirectoryName(applicationDirectoryName, application.HasValue);
        programDataRoot ??= GetCommonApplicationData();
        ArgumentException.ThrowIfNullOrWhiteSpace(programDataRoot);
        if (!Path.IsPathFullyQualified(programDataRoot))
        {
            throw new ArgumentException("The ProgramData root must be an absolute path.", nameof(programDataRoot));
        }

        var root = Path.GetFullPath(programDataRoot);
        var parent = application.HasValue ? Path.Combine(root, "clc-apps") : root;
        return new ClcApplicationPaths(parent, applicationDirectoryName, application?.Id);
    }

    // Check at access time, not during hostless discovery. CommonApplicationData is the trusted boundary.
    internal void CheckConfigurationPath()
    {
        if (ApplicationId is null)
        {
            return;
        }

        try
        {
            CheckEntry(Path.GetDirectoryName(ApplicationDataDirectory)!, directory: true);
            CheckEntry(ApplicationDataDirectory, directory: true);
            CheckEntry(ConfigurationDirectory, directory: true);
            CheckEntry(ConfigurationFilePath, directory: false);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing suffix is handled by the ordinary reader or explicit bootstrap.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new ClcConfigurationException(ClcConfigurationErrorReason.UnreadableFile, ConfigurationFilePath, null, null);
        }

        static void CheckEntry(string path, bool directory)
        {
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) || attributes.HasFlag(FileAttributes.Directory) != directory)
            {
                throw new IOException("Unexpected entry on the application configuration path.");
            }
        }
    }

    internal static void ValidateApplicationDirectoryName(string applicationDirectoryName, bool standard = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectoryName);

        try
        {
            if (StrictUtf8.GetByteCount(applicationDirectoryName) > 255)
            {
                throw new ArgumentException("The application directory name exceeds 255 UTF-8 bytes.", nameof(applicationDirectoryName));
            }
        }
        catch (EncoderFallbackException)
        {
            throw new ArgumentException("The application directory name must contain valid Unicode.", nameof(applicationDirectoryName));
        }

        var extensionSeparator = applicationDirectoryName.IndexOf('.');
        var deviceName = extensionSeparator >= 0
            ? applicationDirectoryName[..extensionSeparator]
            : applicationDirectoryName;
        if (applicationDirectoryName is "." or ".." ||
            Path.IsPathRooted(applicationDirectoryName) ||
            applicationDirectoryName.Contains('/') ||
            applicationDirectoryName.Contains('\\') ||
            applicationDirectoryName.EndsWith(' ') ||
            applicationDirectoryName.EndsWith('.') ||
            applicationDirectoryName.Any(char.IsControl) ||
            applicationDirectoryName.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0 ||
            IsWindowsDeviceName(standard ? deviceName.TrimEnd(' ') : deviceName))
        {
            throw new ArgumentException(
                "The application directory name must be one portable directory name, not a path.",
                nameof(applicationDirectoryName));
        }
    }

    internal static bool IsWindowsDeviceName(string name) =>
        WindowsReservedDirectoryNames.Contains(name) ||
        (name.Length == 4 &&
            (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            name[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3');
}
