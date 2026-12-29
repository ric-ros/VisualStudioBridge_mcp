using System.Diagnostics;
using System.Xml.Linq;
using ModelContextProtocol;

namespace VsMcpBridge;

/// <summary>
/// Everything vs_publish_project does outside the Visual Studio COM thread: finding the
/// publish profile, locating the MSBuild of the same Visual Studio, and running it.
///
/// EnvDTE80 SolutionBuild2.PublishProject is accepted for SDK-style web projects and
/// silently does nothing, so the publish goes through MSBuild with DeployOnBuild, which
/// the Web SDK honours and which decrypts the password in the .pubxml.user when IsGetPasswordEnabled is set.
/// Other projects ignore DeployOnBuild and just build, so they are refused first.
/// </summary>
internal static class PublishRunner
{
    /// <summary>A publish profile as read from its .pubxml. Never the .pubxml.user: it holds the password.</summary>
    internal sealed record Profile(string FilePath, string? WebPublishMethod, string? PublishUrl, string? LastUsedBuildConfiguration);

    /// <summary>The outcome of one MSBuild run.</summary>
    internal sealed record RunResult(int ExitCode, string StandardOutput, string StandardError, TimeSpan Duration)
    {
        internal string Output =>
            string.Join(Environment.NewLine, new[] { StandardOutput, StandardError }.Where(s => s.Length > 0));
    }

    /// <summary>
    /// Finds the profile by matching the name case-insensitively against the .pubxml file
    /// names found next to the project. The path is never built from the input, so a name
    /// with a path separator or a dot can never escape the folder.
    /// </summary>
    internal static Profile ResolveProfile(string projectPath, string profileName)
    {
        var folder = Path.GetDirectoryName(projectPath);
        var directory = folder == null ? null : Path.Combine(folder, "Properties", "PublishProfiles");

        var files = directory == null || !Directory.Exists(directory)
            ? Array.Empty<string>()
            : Directory.GetFiles(directory, "*.pubxml");

        var match = files.FirstOrDefault(f =>
            Path.GetFileNameWithoutExtension(f).Equals(profileName, StringComparison.OrdinalIgnoreCase));

        if (match == null)
        {
            var available = files
                .Select(Path.GetFileNameWithoutExtension)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            throw new McpException(string.IsNullOrWhiteSpace(profileName)
                ? $"profileName is required. Available publish profiles: {(available.Count == 0 ? "(none)" : string.Join(", ", available))}."
                : $"Publish profile '{profileName}' was not found next to '{projectPath}'. " +
                  $"Available publish profiles: {(available.Count == 0 ? "(none)" : string.Join(", ", available))}.");
        }

        return Read(match);
    }

    /// <summary>
    /// Reads only the three facts the result needs from the .pubxml. The .pubxml.user is
    /// never opened: it carries the publish password, which must not leave this process.
    /// </summary>
    private static Profile Read(string file)
    {
        try
        {
            var doc = XDocument.Load(file);
            return new Profile(
                FilePath: file,
                WebPublishMethod: ElementValue(doc, "WebPublishMethod"),
                PublishUrl: ElementValue(doc, "PublishUrl"),
                LastUsedBuildConfiguration: ElementValue(doc, "LastUsedBuildConfiguration"));
        }
        catch (Exception ex)
        {
            throw new McpException($"Could not read the publish profile '{file}': {ex.Message}", ex);
        }
    }

    private static string? ElementValue(XDocument doc, string name) =>
        doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();

    /// <summary>
    /// The MSBuild of the same Visual Studio, derived from the devenv.exe path:
    /// &lt;VS root&gt;\Common7\IDE\devenv.exe, so the VS root is three levels up.
    /// </summary>
    internal static string FindMsBuild(string? devenvPath)
    {
        if (string.IsNullOrWhiteSpace(devenvPath))
        {
            throw new McpException(
                "Could not read the Visual Studio executable path from the DTE object, so the MSBuild of this instance could not be located.");
        }

        var ide = Path.GetDirectoryName(devenvPath);
        var common7 = ide == null ? null : Path.GetDirectoryName(ide);
        var root = common7 == null ? null : Path.GetDirectoryName(common7);
        if (root == null)
        {
            throw new McpException($"Could not derive the Visual Studio root folder from '{devenvPath}'.");
        }

        string[] candidates =
        [
            Path.Combine(root, "MSBuild", "Current", "Bin", "amd64", "MSBuild.exe"),
            Path.Combine(root, "MSBuild", "Current", "Bin", "MSBuild.exe")
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }

        throw new McpException(
            $"MSBuild.exe was not found under '{Path.Combine(root, "MSBuild", "Current", "Bin")}'. " +
            "The Visual Studio installation looks incomplete.");
    }

    /// <summary>
    /// MSBuild splits -p values at ';' and ',' and decodes %xx escapes, so all three
    /// characters are percent-encoded before they go into a property.
    /// </summary>
    internal static string EscapeMsBuildValue(string value) =>
        value.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C");

    internal static string Tail(string output) => output.Length > 3000 ? output[^3000..] : output;

    /// <summary>Runs one publish, after checking that the project can be published this way.</summary>
    internal static async Task<RunResult> RunAsync(
        string msbuildPath,
        string projectPath,
        string profileName,
        string configuration,
        CancellationToken cancellationToken)
    {
        var configurationProperty = $"-p:Configuration={EscapeMsBuildValue(configuration)}";

        await EnsureSupportsDeployOnBuildAsync(msbuildPath, projectPath, configurationProperty, cancellationToken)
            .ConfigureAwait(false);

        return await RunMsBuildAsync(msbuildPath,
            [
                projectPath, "-restore", "-nologo", "-v:minimal", "-nodeReuse:false",
                configurationProperty, "-p:DeployOnBuild=true", "-p:IsGetPasswordEnabled=true",
                $"-p:PublishProfile={EscapeMsBuildValue(profileName)}"
            ],
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Microsoft.NET.Sdk.Publish (web and worker SDKs) sets SupportsDeployOnBuild. Without it
    /// MSBuild only builds and exits 0, which would be reported as a successful publish.
    /// </summary>
    private static async Task EnsureSupportsDeployOnBuildAsync(
        string msbuildPath,
        string projectPath,
        string configurationProperty,
        CancellationToken cancellationToken)
    {
        var run = await RunMsBuildAsync(msbuildPath,
            [projectPath, "-nologo", "-getProperty:SupportsDeployOnBuild", configurationProperty],
            cancellationToken).ConfigureAwait(false);

        if (run.ExitCode != 0)
        {
            throw new McpException(
                $"Could not evaluate '{projectPath}', so nothing was deployed. MSBuild exited with code {run.ExitCode} " +
                $"(-getProperty needs MSBuild 17.8 or later): {Tail(run.Output)}");
        }

        if (!run.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            throw new McpException(
                $"'{Path.GetFileName(projectPath)}' cannot be published this way, so nothing was deployed. " +
                "Only SDK-style web and worker projects can.");
        }
    }

    /// <summary>
    /// Runs MSBuild off the COM thread, so the STA thread is not held for minutes. stdout and
    /// stderr are read concurrently so neither pipe can fill and deadlock the child, and stdin
    /// is closed at once: the server's own stdin carries the MCP protocol and must not be
    /// inherited by MSBuild.
    /// </summary>
    private static async Task<RunResult> RunMsBuildAsync(
        string msbuildPath,
        string[] arguments,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(msbuildPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();

        var stopwatch = Stopwatch.StartNew();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeout = new CancellationTokenSource(VisualStudioTools.BuildTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        try
        {
            await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(process);
            throw timeout.IsCancellationRequested
                ? new McpException(
                    $"MSBuild did not finish within {VisualStudioTools.BuildTimeout.TotalMinutes:0} minutes; the process tree was killed.")
                : new OperationCanceledException(cancellationToken);
        }

        stopwatch.Stop();

        return new RunResult(process.ExitCode,
            await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), stopwatch.Elapsed);
    }

    private static void TryKillTree(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch { /* the process may have exited between the timeout and the kill */ }
    }
}