using Microsoft.Extensions.Configuration;
using System.Security.Cryptography;

namespace SyncSystem.Master.Endpoints;

public static class RecordingContentEndpoints
{
    public static void MapRecordingContentEndpoints(this WebApplication app)
    {
        // PUT /content/recordings/{sessionId}/{logicalNodeId}/chunks/{n}
        app.MapPut("/content/recordings/{sessionId:guid}/{logicalNodeId:int}/chunks/{n:int}",
            async (Guid sessionId, int logicalNodeId, int n, HttpRequest request, IConfiguration cfg, CancellationToken ct) =>
        {
            var nasRoot = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
            if (string.IsNullOrWhiteSpace(nasRoot))
                return Results.Problem("NAS root not configured", statusCode: 503);

            // Validate X-Chunk-SHA256 header (format: sha256:{hex})
            if (!request.Headers.TryGetValue("X-Chunk-SHA256", out var checksumHeader)
                || !checksumHeader.ToString().StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest("Missing or invalid X-Chunk-SHA256 header");

            var expectedHex = checksumHeader.ToString()["sha256:".Length..].Trim().ToLowerInvariant();

            var stagingDir = Path.Combine(nasRoot, "Recordings", "_staging", sessionId.ToString(), logicalNodeId.ToString(), "chunks");
            Directory.CreateDirectory(stagingDir);

            var chunkFinal = Path.Combine(stagingDir, $"{n}");
            if (File.Exists(chunkFinal))
                return Results.StatusCode(409); // already uploaded

            var tmpPath = chunkFinal + ".tmp";
            try
            {
                using var sha = SHA256.Create();
                await using (var tmpStream = File.Create(tmpPath))
                await using (var cs = new CryptoStream(tmpStream, sha, CryptoStreamMode.Write))
                {
                    await request.Body.CopyToAsync(cs, ct);
                }
                var actualHex = Convert.ToHexString(sha.Hash!).ToLowerInvariant();
                if (actualHex != expectedHex)
                {
                    File.Delete(tmpPath);
                    return Results.BadRequest($"SHA-256 mismatch: expected={expectedHex}, actual={actualHex}");
                }
                File.Move(tmpPath, chunkFinal, overwrite: false);
                return Results.NoContent();
            }
            catch
            {
                try { File.Delete(tmpPath); } catch { /* ignore */ }
                throw;
            }
        });

        // POST /content/recordings/{sessionId}/{logicalNodeId}/complete
        app.MapPost("/content/recordings/{sessionId:guid}/{logicalNodeId:int}/complete",
            async (Guid sessionId, int logicalNodeId, IConfiguration cfg, CancellationToken ct) =>
        {
            var nasRoot = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
            if (string.IsNullOrWhiteSpace(nasRoot))
                return Results.Problem("NAS root not configured", statusCode: 503);

            var chunksDir = Path.Combine(nasRoot, "Recordings", "_staging", sessionId.ToString(), logicalNodeId.ToString(), "chunks");
            if (!Directory.Exists(chunksDir))
                return Results.NotFound("Staging directory not found");

            // Find all chunk files (numbered 0..N-1)
            var chunkFiles = Directory.GetFiles(chunksDir)
                .Where(f => int.TryParse(Path.GetFileName(f), out _))
                .OrderBy(f => int.Parse(Path.GetFileName(f)))
                .ToList();

            if (chunkFiles.Count == 0)
                return Results.BadRequest("No chunks found");

            // Verify contiguous
            for (int i = 0; i < chunkFiles.Count; i++)
            {
                var expectedName = i.ToString();
                var actualName = Path.GetFileName(chunkFiles[i]);
                if (actualName != expectedName)
                    return Results.BadRequest($"Missing chunk {i}");
            }

            // Assemble into final zip
            var finalDir = Path.Combine(nasRoot, "Recordings", sessionId.ToString());
            Directory.CreateDirectory(finalDir);
            var finalZip = Path.Combine(finalDir, $"{logicalNodeId}.zip");
            var tmpZip = finalZip + ".tmp";

            await using (var outStream = File.Create(tmpZip))
            {
                foreach (var chunkFile in chunkFiles)
                {
                    await using var chunkStream = File.OpenRead(chunkFile);
                    await chunkStream.CopyToAsync(outStream, ct);
                }
            }

            File.Move(tmpZip, finalZip, overwrite: true);

            // Delete staging directory
            try
            {
                var stagingSessionDir = Path.Combine(nasRoot, "Recordings", "_staging", sessionId.ToString(), logicalNodeId.ToString());
                Directory.Delete(stagingSessionDir, recursive: true);
            }
            catch { /* non-fatal */ }

            return Results.Ok(new { sessionId, logicalNodeId, zipPath = finalZip });
        });

        // GET /content/recordings/{sessionId}/{logicalNodeId}.zip
        app.MapGet("/content/recordings/{sessionId}/{logicalNodeId}.zip",
            (string sessionId, int logicalNodeId, IConfiguration cfg) =>
        {
            var nasRoot = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
            if (string.IsNullOrWhiteSpace(nasRoot))
                return Results.Problem("NAS root not configured", statusCode: 503);

            var zipPath = Path.Combine(nasRoot, "Recordings", sessionId, $"{logicalNodeId}.zip");
            if (!File.Exists(zipPath))
                return Results.NotFound();

            var stream = File.OpenRead(zipPath);
            return Results.File(stream, "application/zip", $"{sessionId}-{logicalNodeId}.zip");
        });
    }
}
