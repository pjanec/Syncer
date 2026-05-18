using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>clean-orphans</c> command — removes version directories without a gate file.</summary>
internal static class CleanOrphansCommand
{
    public static Command Create()
    {
        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var cmd = new Command("clean-orphans", "Remove incomplete version directories (no published.json)");
        cmd.AddOption(nasRootOpt);

        cmd.SetHandler((InvocationContext ctx) =>
        {
            var nasRoot = ctx.ParseResult.GetValueForOption(nasRootOpt)!;

            var bundlesRoot = NasPaths.BundlesRoot(nasRoot);
            if (!Directory.Exists(bundlesRoot))
            {
                Console.WriteLine("Nothing to clean.");
                ctx.ExitCode = 0;
                return;
            }

            int cleaned = 0;

            foreach (var bundleDir in Directory.GetDirectories(bundlesRoot))
            {
                var versionsDir = Path.Combine(bundleDir, "versions");
                if (!Directory.Exists(versionsDir))
                    continue;

                foreach (var versionDir in Directory.GetDirectories(versionsDir))
                {
                    var gate = Path.Combine(versionDir, "published.json");
                    if (!File.Exists(gate))
                    {
                        try
                        {
                            Directory.Delete(versionDir, recursive: true);
                            Console.WriteLine($"Cleaned orphan: {versionDir}");
                            cleaned++;
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"WARN: Could not delete {versionDir}: {ex.Message}");
                        }
                    }
                }
            }

            Console.WriteLine($"Cleaned {cleaned} orphan version(s).");
            ctx.ExitCode = 0;
        });

        return cmd;
    }
}
