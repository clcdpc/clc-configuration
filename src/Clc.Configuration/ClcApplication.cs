using System.Text.RegularExpressions;

namespace Clc.Configuration;

/// <summary>A canonical application identity using the lowercase clc-apps directory under CommonApplicationData.</summary>
public readonly struct ClcApplication
{
    private readonly string? _id;

    private ClcApplication(string id) => _id = id;

    /// <summary>The canonical ID, independent of the deployment's storage directory override.</summary>
    public string Id => _id ?? throw new InvalidOperationException("Use ClcApplication.Standard to specify an application ID.");

    /// <summary>Selects the standard layout without reading configuration or touching the filesystem.</summary>
    /// <param name="applicationId">A portable deployment ID of 1–64 lowercase ASCII letters, digits or hyphens, starting with a letter or digit.</param>
    public static ClcApplication Standard(string applicationId)
    {
        ArgumentNullException.ThrowIfNull(applicationId);
        if (!Regex.IsMatch(applicationId, @"\A[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.CultureInvariant) ||
            ClcApplicationPaths.IsWindowsDeviceName(applicationId))
        {
            throw new ArgumentException(
                "Use 1–64 lowercase ASCII letters, digits or hyphens, starting with a letter or digit. Windows device names are reserved.",
                nameof(applicationId));
        }

        return new ClcApplication(applicationId);
    }
}
