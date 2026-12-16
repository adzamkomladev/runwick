using System.ComponentModel;
using System.Diagnostics;
using Runwick.Core.Tests.Support;

namespace Runwick.Core.Tests;

/// <summary>
/// WF20: each shipped workflow alert fires on a fixture that makes it true and clears when the fixture ends, evaluated by Prometheus' own
/// rule engine (<c>promtool test rules</c>) against ops/prometheus/runwick-alerts.yml. Uses <c>promtool</c> from the PATH, else the
/// <c>prom/prometheus</c> image through Docker (it must already be pulled or pullable).
/// </summary>
[Trait("Category", "Pure")]
[Trait("Item", "WF-B8")]
public sealed class WorkflowAlertFixtureTests
{
    const string Image = "prom/prometheus:v3.5.0";

    static readonly string[] Alerts =
        ["RunwickWorkflowOverdue", "RunwickWorkflowAttentionGrowing", "RunwickWorkflowCleanupFailing", "RunwickWorkflowNoCapableWorker"];

    static string Fixture => Path.Combine(Repo.Root, "tests", "Runwick.Core.Tests", "Alerts", "workflow-alerts.test.yml");

    [Fact]
    [Trait("Case", "WF20")]
    public void Every_shipped_workflow_alert_has_a_fixture_that_is_quiet_then_fires_then_clears()
    {
        var fixture = File.ReadAllText(Fixture).Split('\n').Select(l => l.Trim()).ToList();
        var rules = File.ReadAllText(Path.Combine(Repo.Root, "ops", "prometheus", "runwick-alerts.yml"));
        foreach (var alert in Alerts)
        {
            Assert.Contains("- alert: " + alert, rules, StringComparison.Ordinal);
            Assert.True(fixture.Count(l => l == "alertname: " + alert) >= 3, $"{alert}: needs a quiet, a firing and a cleared check");
        }

        Assert.True(fixture.Count(l => l == "exp_alerts: []") >= 2 * Alerts.Length);
    }

    [Fact]
    [Trait("Case", "WF20")]
    public async Task Each_workflow_alert_fires_on_its_fixture_and_clears_when_it_ends()
    {
        var (exit, output) = await Promtool();
        Assert.True(exit == 0 && output.Contains("SUCCESS", StringComparison.Ordinal), $"promtool test rules exited {exit}:\n{output}");
    }

    static async Task<(int Exit, string Output)> Promtool()
    {
        if (await TryRun("promtool", ["test", "rules", Fixture]) is { } local)
        {
            return local;
        }

        // The image runs as nobody. A private checkout (umask 077) cannot
        // be traversed by that user. Mount only the two public YAML files,
        // preserving the fixture's relative rule path and the checkout modes.
        var staging = Directory.CreateTempSubdirectory("runwick-alerts-");
        try
        {
            static string ContainerPath(string source) => "/repo/" + Path.GetRelativePath(Repo.Root, source).Replace('\\', '/');

            string Mount(string source)
            {
                var copy = Path.Combine(staging.FullName, Path.GetFileName(source));
                File.Copy(source, copy);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
                }

                return copy + ":" + ContainerPath(source) + ":ro";
            }

            var rules = Path.Combine(Repo.Root, "ops", "prometheus", "runwick-alerts.yml");
            return await TryRun("docker", ["run", "--rm", "-v", Mount(Fixture), "-v", Mount(rules),
                "--entrypoint", "/bin/promtool", Image, "test", "rules", ContainerPath(Fixture)])
                ?? (127, "neither promtool nor docker could be started: install promtool, or Docker with " + Image);
        }
        finally
        {
            staging.Delete(recursive: true);
        }
    }

    /// <summary>The exit code and output, or null when the program does not exist.</summary>
    static async Task<(int, string)?> TryRun(string file, string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            start.ArgumentList.Add(a);
        }

        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception)
        {
            return null;
        }

        using (process)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            return (process.ExitCode, await output + await error);
        }
    }
}
