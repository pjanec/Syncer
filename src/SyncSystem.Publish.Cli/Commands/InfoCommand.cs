using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Manifest;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>info</c> command — displays manifest information for a published bundle.</summary>
internal static class InfoCommand
{
    public static Command Create()
    {
        var bundleIdArg = new Argument<string>("bundleId", "Bundle identifier");
        var versionArg  = new Argument<string>("version",  "Version string");

        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var cmd = new Command("info", "Show manifest information for a published bundle");
        cmd.AddArgument(bundleIdArg);
        cmd.AddArgument(versionArg);
        cmd.AddOption(nasRootOpt);

        cmd.SetHandler(async (InvocationContext ctx) =>
        {
            var bundleId = ctx.ParseResult.GetValueForArgument(bundleIdArg);
            var version  = ctx.ParseResult.GetValueForArgument(versionArg);
            var nasRoot  = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var ct       = ctx.GetCancellationToken();

            var manifestPath = NasPaths.ManifestPath(nasRoot, bundleId, version);
            if (!File.Exists(manifestPath))
            {
                Console.Error.WriteLine($"ERROR: manifest.json not found for {bundleId}@{version}");
                ctx.ExitCode = 1;
                return;
            }

            var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
            BundleManifest manifest;
            try
            {
                manifest = ManifestSerializer.Deserialize(manifestBytes);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ERROR: Cannot parse manifest.json: {ex.Message}");
                ctx.ExitCode = 1;
                return;
            }

            Console.WriteLine($"BundleId      : {manifest.BundleId}");
            Console.WriteLine($"Version       : {manifest.Version}");
            Console.WriteLine($"Category      : {manifest.DataCategory}");
            Console.WriteLine($"Container     : {manifest.Container}");
            Console.WriteLine($"PublishedAt   : {manifest.PublishedAt:o}");
            Console.WriteLine($"TotalBytes    : {manifest.TotalBytes:N0}");
            Console.WriteLine($"FileCount     : {manifest.FileCount}");
            Console.WriteLine($"GroupHash     : {manifest.GroupHash}");
            Console.WriteLine($"Activation    : {manifest.Activation?.Mode}");

            if (manifest.Archive is not null)
            {
                Console.WriteLine($"Archive       : {manifest.Archive.Name} ({manifest.Archive.Size:N0} bytes)");
                Console.WriteLine($"ArchiveSha256 : {manifest.Archive.Sha256}");
            }

            ctx.ExitCode = 0;
        });

        return cmd;
    }
}
