using System.Text;

namespace Clc.Configuration;

/// <summary>Opt-in, hostless command handling for applications using the CLC path convention.</summary>
public static class ClcConfigurationCommandLine
{
    private const string ApplicationDataDirectoryOption = "--clc-appdata-directory";

    /// <summary>Prints the application data directory for the standalone discovery command.</summary>
    /// <param name="args">The application's unchanged command-line arguments.</param>
    /// <param name="applicationDirectoryName">The same default directory name used by normal startup.</param>
    /// <param name="exitCode">Zero for success or an unhandled command; 1 for resolution or output failure; 2 for invalid usage.</param>
    /// <param name="standardOutput">The output writer. When omitted, redirected stdout uses BOM-less UTF-8 and interactive output uses Console.Out.</param>
    /// <param name="standardError">The error writer, or Console.Error when omitted.</param>
    /// <returns>True when the discovery command was handled, including failures; otherwise false.</returns>
    /// <remarks>
    /// Call before logging, host construction, or other startup work, and return exitCode when true.
    /// Reads the optional directory name from deployment-local appsettings.json before resolving paths.
    /// Single-file deployments use the directory containing the deployed executable, regardless of invocation spelling, working directory, or bundle extraction.
    /// The library never exits the process. Unrelated arguments are neither changed nor validated.
    /// </remarks>
    public static bool TryHandle(
        string[] args,
        string applicationDirectoryName,
        out int exitCode,
        TextWriter? standardOutput = null,
        TextWriter? standardError = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        exitCode = 0;
        if (!args.Any(argument =>
            string.Equals(argument, ApplicationDataDirectoryOption, StringComparison.Ordinal) ||
            (argument is not null &&
                (argument.StartsWith(ApplicationDataDirectoryOption + "=", StringComparison.Ordinal) ||
                 argument.StartsWith(ApplicationDataDirectoryOption + ":", StringComparison.Ordinal)))))
        {
            return false;
        }

        standardError ??= Console.Error;
        if (args.Length != 1 || args[0] != ApplicationDataDirectoryOption)
        {
            standardError.WriteLine($"Use {ApplicationDataDirectoryOption} alone, without a value or other arguments.");
            exitCode = 2;
            return true;
        }

        string directory;
        try
        {
            directory = ApplicationDirectoryResolver.Resolve(applicationDirectoryName).ApplicationDataDirectory;
        }
        catch (ClcConfigurationException error)
        {
            standardError.WriteLine(error.Message);
            exitCode = 1;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            // Do not echo arguments, exception details, or any configuration values.
            standardError.WriteLine("Unable to resolve the application's CommonApplicationData directory.");
            exitCode = 1;
            return true;
        }

        try
        {
            if (standardOutput is null && Console.IsOutputRedirected)
            {
                var bytes = new UTF8Encoding(false, true).GetBytes(directory + Environment.NewLine);
                using var stdout = Console.OpenStandardOutput();
                stdout.Write(bytes);
            }
            else
            {
                var writer = standardOutput ?? Console.Out;
                var encoding = writer.Encoding;
                var line = directory + writer.NewLine;
                // Some legacy encodings map multiple Unicode characters to the same bytes.
                if (encoding.GetString(encoding.GetBytes(line)) != line)
                {
                    throw new EncoderFallbackException();
                }
                writer.WriteLine(directory);
                writer.Flush();
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            standardError.WriteLine("Unable to write the application data directory.");
            exitCode = 1;
        }
        return true;
    }
}
