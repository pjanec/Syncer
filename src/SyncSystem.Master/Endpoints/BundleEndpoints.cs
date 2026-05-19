using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using SyncSystem.Master.Services;
using SyncSystem.Manifest;

namespace SyncSystem.Master.Endpoints;

public static class BundleEndpoints
{
    public static void MapBundleEndpoints(this WebApplication app)
    {
        app.MapPost("/api/bundles", CreateBundle);
        app.MapGet("/api/bundles", ListBundles);
        app.MapGet("/api/bundles/{bundleId}", GetBundle);
        app.MapPut("/api/bundles/{bundleId}", UpdateBundle);
        app.MapDelete("/api/bundles/{bundleId}", DeleteBundle);
        app.MapPost("/api/bundles/{bundleId}/versions", RegisterVersion);
        app.MapGet("/api/bundles/{bundleId}/versions", ListVersions);
        app.MapPost("/api/bundles/rescan", RescanBundles);
    }

    private static async Task<IResult> CreateBundle(
        BundleDefinitionRequest req,
        IBundleRegistry registry,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.BundleId))
            return Results.Problem("BundleId is required.", statusCode: 400);

        try
        {
            var def = new BundleDefinition
            {
                BundleId = req.BundleId,
                DataCategory = req.DataCategory,
                DefaultScope = req.DefaultScope,
                ActivationMode = req.ActivationMode,
                RetentionCount = req.RetentionCount,
                StaleAfter = req.StaleAfter,
                ChunkSizeBytes = req.ChunkSizeBytes,
                ScopeSpec = req.ScopeSpec,
                RequiredForSession = req.RequiredForSession,
            };
            await registry.RegisterAsync(def, ct);
            return Results.Created($"/api/bundles/{req.BundleId}", MapToSummary(def));
        }
        catch (ConflictException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
    }

    private static async Task<IResult> ListBundles(IBundleRegistry registry, CancellationToken ct)
    {
        var bundles = await registry.ListAsync(ct);
        return Results.Ok(new { items = bundles.Select(MapToSummary).ToList() });
    }

    private static async Task<IResult> GetBundle(string bundleId, IBundleRegistry registry, CancellationToken ct)
    {
        try
        {
            var def = await registry.GetAsync(bundleId, ct);
            return Results.Ok(MapToSummary(def));
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> UpdateBundle(
        string bundleId,
        BundleDefinitionRequest req,
        IBundleRegistry registry,
        CancellationToken ct)
    {
        try
        {
            var def = new BundleDefinition
            {
                BundleId = bundleId,
                DataCategory = req.DataCategory,
                DefaultScope = req.DefaultScope,
                ActivationMode = req.ActivationMode,
                RetentionCount = req.RetentionCount,
                StaleAfter = req.StaleAfter,
                ChunkSizeBytes = req.ChunkSizeBytes,
            };
            await registry.UpdateAsync(def, ct);
            return Results.Ok(MapToSummary(def));
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> DeleteBundle(
        string bundleId,
        IBundleRegistry registry,
        CancellationToken ct)
    {
        try
        {
            await registry.DeleteAsync(bundleId, ct);
            return Results.NoContent();
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> RegisterVersion(
        string bundleId,
        PublishedVersionRequest req,
        IBundleRegistry registry,
        IPublishedVersionStore versionStore,
        IConfiguration config,
        ISnapshotWriter snapshot,
        bool autoRegister = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Version))
            return Results.Problem("Version is required.", statusCode: 400);

        if (string.IsNullOrWhiteSpace(req.ManifestPath))
            return Results.Problem("ManifestPath is required.", statusCode: 400);

        // Check bundle exists
        var exists = await registry.ExistsAsync(bundleId, ct);
        if (!exists)
        {
            if (autoRegister)
            {
                // Auto-register with defaults
                var defaultDef = new BundleDefinition
                {
                    BundleId = bundleId,
                    DataCategory = "RuntimeAsset",
                    DefaultScope = "Fleet",
                    ActivationMode = "atomic-directory-swap",
                    RetentionCount = 3,
                };
                try { await registry.RegisterAsync(defaultDef, ct); }
                catch (ConflictException) { }
            }
            else
            {
                return Results.NotFound($"Bundle '{bundleId}' not found.");
            }
        }

        // Resolve manifest path
        var nasRoot = config["Nas:Root"] ?? "";
        var fullManifestPath = Path.IsPathRooted(req.ManifestPath)
            ? req.ManifestPath
            : Path.Combine(nasRoot, req.ManifestPath);

        if (!File.Exists(fullManifestPath))
            return Results.Problem($"Manifest file not found: {fullManifestPath}", statusCode: 400);

        // Parse and validate manifest
        byte[] manifestBytes;
        try { manifestBytes = await File.ReadAllBytesAsync(fullManifestPath, ct); }
        catch (Exception ex) { return Results.Problem($"Failed to read manifest: {ex.Message}", statusCode: 400); }

        BundleManifest manifest;
        try { manifest = ManifestSerializer.Deserialize(manifestBytes); }
        catch (Exception ex) { return Results.Problem($"Invalid manifest JSON: {ex.Message}", statusCode: 400); }

        // Cross-check
        if (!string.Equals(manifest.BundleId, bundleId, StringComparison.OrdinalIgnoreCase))
            return Results.Problem($"Manifest bundleId '{manifest.BundleId}' does not match '{bundleId}'.", statusCode: 400);

        if (!string.Equals(manifest.Version, req.Version, StringComparison.OrdinalIgnoreCase))
            return Results.Problem($"Manifest version '{manifest.Version}' does not match '{req.Version}'.", statusCode: 400);

        // Validate manifest
        var validationResult = ManifestValidator.Validate(manifest);
        if (!validationResult.IsValid)
            return Results.Problem(new Microsoft.AspNetCore.Mvc.ProblemDetails
            {
                Status = 400,
                Title = "Manifest validation failed",
                Extensions = { ["errors"] = validationResult.Errors }
            });

        // Record version
        try
        {
            await versionStore.RecordVersionAsync(bundleId, manifest, ct);
            snapshot.MarkDirty();
            return Results.Created($"/api/bundles/{bundleId}/versions/{req.Version}",
                new PublishedVersionSummary(bundleId, req.Version, manifest.PublishedAt, manifest.GroupHash, req.ManifestPath));
        }
        catch (ConflictException ex)
        {
            return Results.Problem(ex.Message, statusCode: 409);
        }
    }

    private static async Task<IResult> ListVersions(
        string bundleId,
        IPublishedVersionStore versionStore,
        IBundleRegistry registry,
        CancellationToken ct)
    {
        if (!await registry.ExistsAsync(bundleId, ct))
            return Results.NotFound();

        var versions = await versionStore.GetVersionsAsync(bundleId, ct);
        return Results.Ok(new
        {
            items = versions.Select(v => new PublishedVersionSummary(v.BundleId, v.Version, v.PublishedAt, v.GroupHash, v.ManifestPath)).ToList()
        });
    }

    private static BundleSummary MapToSummary(BundleDefinition def) =>
        new(def.BundleId, def.DataCategory, def.ActivationMode, def.RetentionCount);

    private static async Task<IResult> RescanBundles(
        IBundleRegistry registry,
        IPublishedVersionStore versionStore,
        IConfiguration config,
        ISnapshotWriter snapshot,
        CancellationToken ct)
    {
        var nasRoot = config["Nas:Root"] ?? "";
        if (string.IsNullOrWhiteSpace(nasRoot) || !Directory.Exists(nasRoot))
            return Results.Ok(new RescanResponse(DateTimeOffset.UtcNow, 0, 0, Array.Empty<NewVersionInfo>()));

        var bundlesDir = Path.Combine(nasRoot, "bundles");
        if (!Directory.Exists(bundlesDir))
            return Results.Ok(new RescanResponse(DateTimeOffset.UtcNow, 0, 0, Array.Empty<NewVersionInfo>()));

        var bundlesScanned = 0;
        var versionsAdded = 0;
        var newVersions = new List<NewVersionInfo>();

        foreach (var bundleDir in Directory.GetDirectories(bundlesDir))
        {
            var bundleId = Path.GetFileName(bundleDir);
            bundlesScanned++;

            var versionsDir = Path.Combine(bundleDir, "versions");
            if (!Directory.Exists(versionsDir)) continue;

            // Auto-register bundle if not known
            if (!await registry.ExistsAsync(bundleId, ct))
            {
                var def = new BundleDefinition
                {
                    BundleId = bundleId,
                    DataCategory = "RuntimeAsset",
                    DefaultScope = "Fleet",
                    ActivationMode = "atomic-directory-swap",
                    RetentionCount = 3,
                };
                try { await registry.RegisterAsync(def, ct); }
                catch (ConflictException) { /* race condition, ignore */ }
            }

            foreach (var versionDir in Directory.GetDirectories(versionsDir))
            {
                var manifestPath = Path.Combine(versionDir, "manifest.json");
                if (!File.Exists(manifestPath)) continue;

                try
                {
                    var bytes = await File.ReadAllBytesAsync(manifestPath, ct);
                    var manifest = ManifestSerializer.Deserialize(bytes);

                    await versionStore.RecordVersionAsync(bundleId, manifest, ct);
                    versionsAdded++;
                    newVersions.Add(new NewVersionInfo(bundleId, manifest.Version, manifest.PublishedAt));
                    snapshot.MarkDirty();
                }
                catch (ConflictException) { /* already recorded, skip */ }
                catch (Exception) { /* malformed manifest, skip */ }
            }
        }

        return Results.Ok(new RescanResponse(DateTimeOffset.UtcNow, bundlesScanned, versionsAdded, newVersions));
    }
}
