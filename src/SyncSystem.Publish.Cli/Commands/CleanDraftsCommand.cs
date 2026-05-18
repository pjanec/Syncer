using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>clean-drafts</c> command — removes orphaned draft directories.</summary>
internal static class CleanDraftsCommand
{
    public static Command Create()
    {
        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var olderThanOpt = new Option<int?>("--older-than",
            "Only clean drafts older than this many minutes");

        var cmd = new Command("clean-drafts", "Remove orphaned draft directories from NAS");
        cmd.AddOption(nasRootOpt);
        cmd.AddOption(olderThanOpt);

        cmd.SetHandler((InvocationContext ctx) =>
        {
            var nasRoot   = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var olderThan = ctx.ParseResult.GetValueForOption(olderThanOpt);

            var bundlesRoot = NasPaths.BundlesRoot(nasRoot);
            if (!Directory.Exists(bundlesRoot))
            {
                Console.WriteLine("Nothing to clean.");
                ctx.ExitCode = 0;
                return;
            }

            var cutoff   = olderThan.HasValue
                ? DateTime.UtcNow.AddMinutes(-olderThan.Value)
                : DateTime.MinValue;
            int cleaned  = 0;

            foreach (var bundleDir in Directory.GetDirectories(bundlesRoot))
            {
                var draftsDir = Path.Combine(bundleDir, "drafts");
                if (!Directory.Exists(draftsDir))
                    continue;

                foreach (var draftDir in Directory.GetDirectories(draftsDir))
                {
                    var info = new DirectoryInfo(draftDir);
                    if (info.CreationTimeUtc <= cutoff || olderThan is null)
                    {
                        try
                        {
                            Directory.Delete(draftDir, recursive: true);
                            Console.WriteLine($"Cleaned: {draftDir}");
                            cleaned++;
                        }
                        catch (Exception ex)
                        {
                            Console.Error.WriteLine($"WARN: Could not delete {draftDir}: {ex.Message}");
                        }
                    }
                }
            }

            Console.WriteLine($"Cleaned {cleaned} draft(s).");
            ctx.ExitCode = 0;
        });

        return cmd;
    }
}
