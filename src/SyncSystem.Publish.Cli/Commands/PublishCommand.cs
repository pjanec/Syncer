using System.CommandLine;
using System.CommandLine.Invocation;
using SyncSystem.Manifest;
using SyncSystem.Publish;

namespace SyncSystem.Publish.Cli.Commands;

/// <summary>The <c>publish</c> command — builds and publishes a bundle to NAS.</summary>
internal static class PublishCommand
{
    public static Command Create()
    {
        var bundleIdArg  = new Argument<string>("bundleId",  "Bundle identifier");
        var versionArg   = new Argument<string>("version",   "Version string");

        var sourceDirOpt = new Option<string>("--source-dir",
            "Local directory containing the bundle payload") { IsRequired = true };

        var nasRootOpt = new Option<string>("--nas-root",
            "Root path of the NAS share") { IsRequired = true };

        var categoryOpt = new Option<string>("--category",
            () => "RuntimeAsset",
            "Data category: RuntimeAsset | Config | Dataset | ChunkedHugeFile");

        var parallelOpt = new Option<int>("--parallel",
            () => 4,
            "Degree of parallelism for hashing");

        var noLatestOpt = new Option<bool>("--no-latest",
            "Skip updating latest.json");

#if TESTING_ENABLED
        var failAfterOpt = new Option<string?>("--fail-after",
            "Inject deliberate failure at this pipeline point (testing only)");
#endif

        var cmd = new Command("publish", "Publish a bundle to NAS");
        cmd.AddArgument(bundleIdArg);
        cmd.AddArgument(versionArg);
        cmd.AddOption(sourceDirOpt);
        cmd.AddOption(nasRootOpt);
        cmd.AddOption(categoryOpt);
        cmd.AddOption(parallelOpt);
        cmd.AddOption(noLatestOpt);
#if TESTING_ENABLED
        cmd.AddOption(failAfterOpt);
#endif

        cmd.SetHandler(async (InvocationContext ctx) =>
        {
            var bundleId  = ctx.ParseResult.GetValueForArgument(bundleIdArg);
            var version   = ctx.ParseResult.GetValueForArgument(versionArg);
            var sourceDir = ctx.ParseResult.GetValueForOption(sourceDirOpt)!;
            var nasRoot   = ctx.ParseResult.GetValueForOption(nasRootOpt)!;
            var category  = ParseCategory(ctx.ParseResult.GetValueForOption(categoryOpt));
            var parallel  = ctx.ParseResult.GetValueForOption(parallelOpt);
            var noLatest  = ctx.ParseResult.GetValueForOption(noLatestOpt);

#if TESTING_ENABLED
            var failAfterStr = ctx.ParseResult.GetValueForOption(failAfterOpt);
            PublishFailurePoint? failAfter = Enum.TryParse<PublishFailurePoint>(failAfterStr, out var fp)
                ? fp : null;
#else
            PublishFailurePoint? failAfter = null;
#endif

            var req = new PublishRequest
            {
                BundleId  = bundleId,
                Version   = version,
                SourceDir = sourceDir,
                NasRoot   = nasRoot,
                Category  = category,
                Parallel  = parallel,
                NoLatest  = noLatest,
                FailAfter = failAfter,
            };

            ctx.ExitCode = await Publisher.PublishAsync(req, Console.Out, ctx.GetCancellationToken())
                .ConfigureAwait(false);
        });

        return cmd;
    }

    private static DataCategory ParseCategory(string? value) =>
        value switch
        {
            "Config"          => DataCategory.Config,
            "Dataset"         => DataCategory.Dataset,
            "ChunkedHugeFile" => DataCategory.ChunkedHugeFile,
            _                 => DataCategory.RuntimeAsset,
        };
}
