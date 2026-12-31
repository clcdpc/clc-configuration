using System.Runtime.InteropServices;
using Microsoft.Extensions.Hosting;

namespace Clc.Configuration;

internal static class ConfigurationBootstrap
{
    internal static void AddFromFile(
        IHostApplicationBuilder builder,
        ClcApplicationPaths paths,
        string? exampleConfigurationPath,
        Action recordPaths)
    {
        ArgumentNullException.ThrowIfNull(builder);
        paths.CheckConfigurationPath();
        var configurationPath = paths.ConfigurationFilePath;

        Dictionary<string, string?> configuration;
        try
        {
            configuration = ExternalConfigurationLoader.ReadSnapshot(configurationPath, rejectPlaceholders: true);
        }
        catch (ClcConfigurationException error) when (error.Reason == ClcConfigurationErrorReason.MissingFile)
        {
            var examplePath = ResolveExamplePath(builder.Environment.ContentRootPath, exampleConfigurationPath);
            CreateConfiguration(examplePath, paths);
            throw Error(ClcConfigurationErrorReason.ConfigurationCreated, configurationPath);
        }

        ExternalConfigurationLoader.ReplaceConfiguration(builder.Configuration, configuration, recordPaths);
    }

    private static string ResolveExamplePath(string contentRootPath, string? exampleConfigurationPath)
    {
        if (exampleConfigurationPath is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(exampleConfigurationPath);
            if (Path.IsPathRooted(exampleConfigurationPath) && !Path.IsPathFullyQualified(exampleConfigurationPath))
            {
                throw new ArgumentException(
                    "The example path must be fully qualified or relative to the host content root, not drive-relative.",
                    nameof(exampleConfigurationPath));
            }
        }

        return Path.GetFullPath(Path.Combine(contentRootPath,
            exampleConfigurationPath ?? Path.Combine("config", "example.json")));
    }

    private static void CreateConfiguration(string examplePath, ClcApplicationPaths paths)
    {
        FileStream source;
        try
        {
            source = new FileStream(examplePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            throw Error(ClcConfigurationErrorReason.ExampleFileMissing, examplePath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Error(ClcConfigurationErrorReason.ExampleFileUnreadable, examplePath);
        }

        using (source)
        {
            CopyConfiguration(source, paths);
        }
    }

    internal static void CopyConfiguration(Stream source, ClcApplicationPaths paths)
    {
        var directory = paths.ConfigurationDirectory;
        var configurationPath = paths.ConfigurationFilePath;
        string? ownedTempPath = null;
        try
        {
            paths.CheckConfigurationPath();
            Directory.CreateDirectory(directory);
            paths.CheckConfigurationPath();
            var tempPath = Path.Combine(directory, Path.GetRandomFileName());
            using (var destination = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownedTempPath = tempPath;
                source.CopyTo(destination);
            }

            paths.CheckConfigurationPath();
            if (OperatingSystem.IsWindows())
            {
                File.Move(tempPath, configurationPath, overwrite: false);
                ownedTempPath = null;
            }
            // On Unix, File.Move can check existence and then rename over a racing writer.
            // link publishes the completed file only if the name is free. Finally unlinks our temp name.
            else if (Link(tempPath, configurationPath) != 0)
            {
                throw Error(ClcConfigurationErrorReason.BootstrapFailed, configurationPath);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Error(ClcConfigurationErrorReason.BootstrapFailed, configurationPath);
        }
        finally
        {
            if (ownedTempPath is not null)
            {
                try
                {
                    paths.CheckConfigurationPath();
                    File.Delete(ownedTempPath);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ClcConfigurationException)
                {
                    // Never follow a redirected directory to clean up an interrupted copy.
                }
            }
        }
    }

    [DllImport("libc", EntryPoint = "link", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern int Link(string existingPath, string newPath);

    private static ClcConfigurationException Error(ClcConfigurationErrorReason reason, string path) =>
        new(reason, path, null, null);
}
