using System.CommandLine;
using System.CommandLine.Invocation;
using System.Security.Cryptography;
using System.Text.Json;
using SyncSystem.Manifest;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>verify</c> command — checks an existing published bundle for integrity.</summary>
internal static class VerifyCommand
{
    public static Command Create()
    {
        var bundleIdArg = new Argument<string>("bundleId", "Bundle identifier");
        var versionArg  = new Argument<string>("version",  "Version string");

        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var levelOpt = new Option<int>("--level",
            () => 1,
            "Verification level: 1=manifest check, 2=file hash check");

        var cmd = new Command("verify", "Verify an existing published bundle");
        cmd.AddArgument(bundleIdArg);
        cmd.AddArgument(versionArg);
        cmd.AddOption(nasRootOpt);
        cmd.AddOption(levelOpt);

        cmd.SetHandler(async (InvocationContext ctx) =>
        {
            var bundleId = ctx.ParseResult.GetValueForArgument(bundleIdArg);
            var version  = ctx.ParseResult.GetValueForArgument(versionArg);
            var nasRoot  = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var level    = ctx.ParseResult.GetValueForOption(levelOpt);
            var ct       = ctx.GetCancellationToken();

            var versionDir   = NasPaths.VersionDir(nasRoot, bundleId, version);
            var manifestPath = NasPaths.ManifestPath(nasRoot, bundleId, version);

            if (!File.Exists(manifestPath))
            {
                Console.Error.WriteLine($"ERROR: manifest.json not found at {manifestPath}");
                ctx.ExitCode = 5;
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
                ctx.ExitCode = 5;
                return;
            }

            var result = ManifestValidator.Validate(manifest);
            if (!result.IsValid)
            {
                Console.Error.WriteLine("ERROR: Manifest validation failed:");
                foreach (var err in result.Errors)
                    Console.Error.WriteLine($"  - {err}");
                ctx.ExitCode = 5;
                return;
            }

            Console.WriteLine($"OK: manifest.json valid for {bundleId}@{version}");

            if (level >= 2 && manifest.Archive is not null)
            {
                var zipPath = Path.Combine(versionDir, manifest.Archive.Name);
                if (!File.Exists(zipPath))
                {
                    Console.Error.WriteLine($"ERROR: Archive not found: {zipPath}");
                    ctx.ExitCode = 5;
                    return;
                }

                byte[] actualHash;
                await using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read,
                                 FileShare.Read, 65536, useAsync: true))
                {
                    actualHash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                }

                var actualSha256 = HashFormat.Format(actualHash);
                if (!string.Equals(actualSha256, manifest.Archive.Sha256, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine("ERROR: Archive SHA-256 mismatch");
                    ctx.ExitCode = 5;
                    return;
                }

                Console.WriteLine($"OK: archive hash verified");
            }

            ctx.ExitCode = 0;
        });

        return cmd;
    }
}
