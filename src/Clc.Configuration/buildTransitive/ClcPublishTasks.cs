using System;
using System.IO;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

public sealed class ClcValidatePublishFiles : Task
{
    public ITaskItem[] Files { get; set; } = Array.Empty<ITaskItem>();

    [Required]
    public string DestinationMetadata { get; set; }

    public bool CheckOriginalItemSpec { get; set; }
    public bool CopyToFileSystem { get; set; }

    public override bool Execute() =>
        Validate(Files, DestinationMetadata, CheckOriginalItemSpec, CopyToFileSystem, Log);

    internal static bool Validate(ITaskItem[] files, string destinationMetadata, bool checkOriginalItemSpec,
        bool copyToFileSystem, TaskLoggingHelper log)
    {
        var windows = Path.DirectorySeparatorChar == '\\';
        foreach (var file in files)
        {
            var destination = file.GetMetadata(destinationMetadata);
            if (IsOperationalName(file.ItemSpec, windows) ||
                (checkOriginalItemSpec && IsOperationalName(file.GetMetadata("OriginalItemSpec"), windows)) ||
                IsOperationalName(destination, windows && copyToFileSystem))
            {
                log.LogError(null, "CLC_CONFIG001", null, null, 0, 0, 0, 0,
                    "Operational application.json must remain outside publish output. " +
                    "Set CopyToPublishDirectory=Never or remove the publish item. Forbidden output: {0}.", destination);
                return false;
            }
        }
        return true;
    }

    private static bool IsOperationalName(string path, bool normalizeWindowsFileName)
    {
        var fileName = path.Substring(Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1);
        // Windows regular filesystem paths drop trailing spaces and periods.
        if (normalizeWindowsFileName)
        {
            fileName = fileName.TrimEnd(' ', '.');
        }
        return string.Equals(fileName, "application.json", StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class GenerateBundle : Microsoft.NET.Build.Tasks.GenerateBundle
{
    public override bool Execute() =>
        ClcValidatePublishFiles.Validate(FilesToBundle, "RelativePath", false, false, Log) && base.Execute();
}
