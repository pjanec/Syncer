using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>list</c> command — lists bundles and optionally their versions on NAS.</summary>
internal static class ListCommand
{
    public static Command Create()
    {
        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var bundleOpt = new Option<string?>("--bundle",
            "Filter to a specific bundle ID");

        var cmd = new Command("list", "List published bundles on NAS");
        cmd.AddOption(nasRootOpt);
        cmd.AddOption(bundleOpt);

        cmd.SetHandler((InvocationContext ctx) =>
        {
            var nasRoot  = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var bundleId = ctx.ParseResult.GetValueForOption(bundleOpt);

            var bundlesRoot = NasPaths.BundlesRoot(nasRoot);
            if (!Directory.Exists(bundlesRoot))
            {
                Console.WriteLine("(no bundles published yet)");
                ctx.ExitCode = 0;
                return;
            }

            if (bundleId is not null)
            {
                ListVersions(bundlesRoot, bundleId);
            }
            else
            {
                foreach (var dir in Directory.GetDirectories(bundlesRoot).OrderBy(d => d))
                {
                    var name = Path.GetFileName(dir);
                    var versionCount = Directory.Exists(Path.Combine(dir, "versions"))
                        ? Directory.GetDirectories(Path.Combine(dir, "versions")).Length : 0;
                    Console.WriteLine($"{name}  ({versionCount} version{(versionCount == 1 ? "" : "s")})");
                    ListVersions(bundlesRoot, name);
                }
            }

            ctx.ExitCode = 0;
        });

        return cmd;
    }

    private static void ListVersions(string bundlesRoot, string bundleId)
    {
        var versionsDir = Path.Combine(bundlesRoot, bundleId, "versions");
        if (!Directory.Exists(versionsDir))
            return;

        foreach (var dir in Directory.GetDirectories(versionsDir).OrderBy(d => d))
        {
            var version     = Path.GetFileName(dir);
            var hasGate     = File.Exists(Path.Combine(dir, "published.json"));
            var status      = hasGate ? "published" : "incomplete";
            Console.WriteLine($"  {bundleId}@{version}  [{status}]");
        }
    }
}
