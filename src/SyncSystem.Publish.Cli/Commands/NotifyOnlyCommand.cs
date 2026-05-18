using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>notify-only</c> command — writes the gate file without re-publishing.</summary>
internal static class NotifyOnlyCommand
{
    public static Command Create()
    {
        var bundleIdArg = new Argument<string>("bundleId", "Bundle identifier");
        var versionArg  = new Argument<string>("version",  "Version string");

        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var cmd = new Command("notify-only",
            "Write gate file for an already-committed version (idempotent)");
        cmd.AddArgument(bundleIdArg);
        cmd.AddArgument(versionArg);
        cmd.AddOption(nasRootOpt);

        cmd.SetHandler(async (InvocationContext ctx) =>
        {
            var bundleId = ctx.ParseResult.GetValueForArgument(bundleIdArg);
            var version  = ctx.ParseResult.GetValueForArgument(versionArg);
            var nasRoot  = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var ct       = ctx.GetCancellationToken();

            var versionDir   = NasPaths.VersionDir(nasRoot, bundleId, version);
            var manifestPath = NasPaths.ManifestPath(nasRoot, bundleId, version);

            if (!File.Exists(manifestPath))
            {
                Console.Error.WriteLine($"ERROR: manifest.json not found for {bundleId}@{version}");
                ctx.ExitCode = 10;
                return;
            }

            if (File.Exists(NasPaths.PublishedJsonPath(nasRoot, bundleId, version)))
            {
                Console.WriteLine($"Gate file already exists for {bundleId}@{version}");
                ctx.ExitCode = 0;
                return;
            }

            try
            {
                await GateWriter.WriteAsync(
                    versionDir, bundleId, version,
                    PublishedByBuilder.Build(), Guid.NewGuid(), ct)
                    .ConfigureAwait(false);
                Console.WriteLine($"Gate file written for {bundleId}@{version}");
                ctx.ExitCode = 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR: Failed to write gate: {ex.Message}");
                ctx.ExitCode = 10;
            }
        });

        return cmd;
    }
}
