using System.Buffers.Binary;
using System.Reflection;
using System.Text.Json;

namespace Clc.Configuration;

internal static class ApplicationDirectoryResolver
{
    // The optional locations allow isolated tests to run the same selection and path resolution.
    internal static ClcApplicationPaths Resolve(string defaultName, string? baseDirectory = null, string? programDataRoot = null)
    {
        ClcApplicationPaths.ValidateApplicationDirectoryName(defaultName);
        return ResolveCore(defaultName, null, baseDirectory, programDataRoot);
    }

    internal static ClcApplicationPaths Resolve(ClcApplication application, string? baseDirectory = null, string? programDataRoot = null) =>
        ResolveCore(application.Id, application, baseDirectory, programDataRoot);

    private static ClcApplicationPaths ResolveCore(string defaultName, ClcApplication? application, string? baseDirectory, string? programDataRoot)
    {
        var path = Path.Combine(baseDirectory ?? GetDeploymentDirectory(), "appsettings.json");
        var name = ReadOverride(path, application.HasValue) ?? defaultName;
        return ClcApplicationPaths.Create(name, programDataRoot, application);
    }

    private static string GetDeploymentDirectory()
    {
        var applicationBase = AppContext.BaseDirectory;
        if (Assembly.GetEntryAssembly() is null)
        {
            return applicationBase;
        }

        var executable = Environment.ProcessPath;
        if (executable is null || !Path.IsPathFullyQualified(executable))
        {
            throw new InvalidOperationException("Unable to locate the deployed application executable.");
        }

        executable = Path.GetFullPath(executable);
        var executableDirectory = Path.GetDirectoryName(executable)!;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(executableDirectory, Path.TrimEndingDirectorySeparator(applicationBase), comparison))
        {
            return applicationBase;
        }

        return IsBundle(executable) ? executableDirectory : applicationBase;
    }

    private static bool IsBundle(string executable)
    {
        // SDK apphosts store the bundle header offset immediately before this marker.
        // https://github.com/dotnet/runtime/blob/v10.0.0/src/installer/managed/Microsoft.NET.HostModel/Bundle/Bundler.cs
        ReadOnlySpan<byte> signature =
        [
            0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
            0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
            0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
            0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae
        ];
        using var file = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Span<byte> buffer = stackalloc byte[4096];
        var overlap = sizeof(long) + signature.Length - 1;
        var retained = 0;
        while (true)
        {
            var count = file.ReadAtLeast(buffer[retained..], buffer.Length - retained, false);
            var chunk = buffer[..(retained + count)];
            var marker = chunk.Length < overlap + 1 ? -1 : chunk[sizeof(long)..].IndexOf(signature);
            if (marker >= 0)
            {
                var headerOffset = BinaryPrimitives.ReadInt64LittleEndian(chunk[marker..]);
                return headerOffset > file.Position - chunk.Length + marker + overlap &&
                    headerOffset < file.Length;
            }
            if (chunk.Length < buffer.Length)
            {
                return false;
            }

            chunk[^overlap..].CopyTo(buffer);
            retained = overlap;
        }
    }

    private static string? ReadOverride(string path, bool standard)
    {
        // Check the entry itself: opening a dangling symlink reports file-not-found too.
        // File.Exists would also silently treat access errors as an absent override.
        try
        {
            File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new ClcConfigurationException(ClcConfigurationErrorReason.UnreadableFile, path, null, null);
        }

        var bytes = ExternalConfigurationLoader.ReadJsonBytes(path)
            ?? throw new ClcConfigurationException(ClcConfigurationErrorReason.UnreadableFile, path, null, null);
        using var document = ExternalConfigurationLoader.ParseJson(path, bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new ClcConfigurationException(ClcConfigurationErrorReason.InvalidRootShape, path, null, null);
        }

        var section = FindProperty(document.RootElement, "ClcConfiguration", path);
        if (section.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }
        if (section.ValueKind != JsonValueKind.Object)
        {
            throw InvalidOverride(path);
        }

        var property = FindProperty(section, "ApplicationDirectoryName", path);
        if (property.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }
        if (property.ValueKind != JsonValueKind.String)
        {
            throw InvalidOverride(path);
        }

        try
        {
            var name = property.GetString()!;
            ClcApplicationPaths.ValidateApplicationDirectoryName(name, standard);
            return name;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // Decoding a string with an unpaired escaped surrogate can also fail here.
            throw InvalidOverride(path);
        }
    }

    private static JsonElement FindProperty(JsonElement obj, string name, string path)
    {
        JsonElement match = default;
        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(ExternalConfigurationLoader.GetPropertyName(path, property), name, StringComparison.OrdinalIgnoreCase))
            {
                if (match.ValueKind != JsonValueKind.Undefined)
                {
                    throw InvalidOverride(path);
                }
                match = property.Value;
            }
        }
        return match;
    }

    private static ClcConfigurationException InvalidOverride(string path) =>
        new(ClcConfigurationErrorReason.InvalidApplicationDirectoryOverride, path, null, null);
}
