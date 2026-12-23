#nullable enable

namespace NServiceBus.ServicePlatform.Connector.UnitTests;

using System;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;

static partial class PublishWarnings
{
    public static void AssertNoWarnings(string output) =>
        Assert.That(FindWarnings(output), Is.Empty, "The publish emitted IL warnings.");

    public static string[] FindWarnings(string output) =>
        [.. Find(output, WarningCode()).Where(line => !IsCoreWarningFixedByUnreleasedAlpha(line))];

    public static void AssertNoConnectorWarnings(string output) =>
        Assert.That(FindConnectorWarnings(output), Is.Empty, "The connector emitted trim or Native AOT warnings.");

    public static string[] FindConnectorWarnings(string output) => Find(output, ConnectorWarning());

    public static string[] FindConsumerWarnings(string output, string projectDirectory, params string[] warningCodes)
    {
        var comparison = projectDirectory.Contains('\\')
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var directory = NormalizePath(projectDirectory).TrimEnd('/') + "/";
        return [.. Lines(output).Where(line =>
        {
            var file = WarningFilePath().Match(line);
            var warning = WarningCode().Match(line);
            return file.Success && warning.Success && warningCodes.Contains(warning.Groups["code"].Value, StringComparer.OrdinalIgnoreCase)
                && NormalizePath(file.Groups["path"].Value).StartsWith(directory, comparison);
        }).Distinct()];
    }

    // Remove with the Core alpha that contains Particular/NServiceBus#8115, which fixes these Core warnings.
    static bool IsCoreWarningFixedByUnreleasedAlpha(string line) =>
        CoreWarning().IsMatch(line) && WarningCode().Match(line).Groups["code"].Value.ToUpperInvariant() is "IL2057" or "IL2110";

    static string[] Find(string output, Regex warning) => [.. Lines(output).Where(line => warning.IsMatch(line)).Distinct()];

    static string[] Lines(string output) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);

    // On macOS the compiler can resolve the /var symlink in a temporary project path.
    static string NormalizePath(string path) =>
        path.StartsWith("/private/var/", StringComparison.Ordinal) ? path["/private".Length..] : path.Replace('\\', '/');

    [GeneratedRegex(@"warning (?<code>IL\d{4}):", RegexOptions.IgnoreCase)]
    private static partial Regex WarningCode();

    [GeneratedRegex(@"^\s*(?<path>.+?)\(\d+(,\d+)*\): ")]
    private static partial Regex WarningFilePath();

    // Matches the Core assembly only: the connector and the platform packages also declare types in the NServiceBus namespace.
    [GeneratedRegex("""
        (?:
            (?:\bNServiceBus\.Core(?:[/\\]|\.dll\b)|fastexpressioncompiler\.internal\.src|particular\.licensing\.sources)
            .*? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* Assembly\s 'NServiceBus\.Core'
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex CoreWarning();

    // ILLink can report a connector member without a source location; CI builds report source paths as /_/src/....
    [GeneratedRegex("""
        (?:
            (?:[/\\]src[/\\]NServiceBus\.ServicePlatform\.Connector[/\\]|\bNServiceBus\.ServicePlatform\.Connector\.dll\b)
            .*? warning\s IL[23]\d{3}:
          | ^\s* (?:NServiceBus\.ServicePlatform|NServiceBus\.JsonTimeSpanConverterFactory) .*? :\s*
            (?:(?:Trim|AOT)\s analysis\s)? warning\s IL[23]\d{3}:
          | warning\s IL[23]\d{3}: \s* (?:(?:Method|Field|Type)\s+'?)?
            (?:NServiceBus\.ServicePlatform|NServiceBus\.JsonTimeSpanConverterFactory|Assembly\s 'NServiceBus\.ServicePlatform\.Connector')
        )
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex ConnectorWarning();
}
