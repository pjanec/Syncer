using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using SyncSystem.Manifest;
using ManifestCompressionMode = SyncSystem.Manifest.CompressionMode;

namespace SyncSystem.Publish;

/// <summary>
/// Orchestrates the full publish pipeline: source scan -> draft -> verify -> commit -> gate -> latest pointer.
/// </summary>
public static class Publisher
{
    // Extensions that are already compressed - use Store rather than Deflate.
    private static readonly HashSet<string> CompressedExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".gz", ".7z", ".rar",
            ".png", ".jpg", ".jpeg", ".webp",
            ".dds", ".bc7", ".bc3", ".ktx2",
            ".ogg", ".opus", ".mp3",
            ".mp4", ".webm", ".h264", ".h265",
        };

    private static readonly DateTimeOffset ZipEpoch =
        new(new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

    // ── Public entry point ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Runs the publish pipeline for <paramref name="req"/>.
    /// Writes <c>LOG_FILE=&lt;path&gt;</c> as the first line of <paramref name="stdout"/>.
    /// </summary>
    /// <returns>Exit code: 0 success, 1 validation, 2 source unreadable, 3 NAS unreachable,
    /// 4 version conflict, 5 verify fail, 6 rename fail, 99 unhandled/aborted.</returns>
    public static async Task<int> PublishAsync(
        PublishRequest req,
        TextWriter stdout,
        TextWriter? stderr = null,
        CancellationToken ct = default)
    {
        var runId   = Guid.NewGuid().ToString("N")[..8];
        var logPath = Path.Combine(Path.GetTempPath(), "SyncSystem.Logs", runId, "current.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);

        stdout.WriteLine($"LOG_FILE={logPath}");
        stdout.Flush();

        await using var log = new StreamWriter(logPath, append: false,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var draftDir = string.Empty;

        try
        {
            Log(log, "INFO ", "publish.start",
                ("bundleId", req.BundleId), ("version", req.Version), ("category", req.Category));

            // ── 1. Validate source directory ─────────────────────────────────────────
            if (!Directory.Exists(req.SourceDir))
            {
                Log(log, "ERROR", "source.missing", ("path", req.SourceDir));
                WriteStderr(stderr, 2, $"source directory not found: {req.SourceDir}");
                return 2;
            }

            // Check for empty source directory
            if (!Directory.EnumerateFiles(req.SourceDir, "*", SearchOption.AllDirectories).Any())
            {
                Log(log, "ERROR", "source.empty", ("path", req.SourceDir));
                WriteStderr(stderr, 1, $"source directory is empty: {req.SourceDir}");
                return 1;
            }

            // ── 2. Validate NAS accessibility ──────────────────────────────────────
            if (!Directory.Exists(req.NasRoot))
            {
                Log(log, "ERROR", "nas.unreachable", ("path", req.NasRoot));
                WriteStderr(stderr, 3, $"NAS root unreachable: {req.NasRoot}");
                return 3;
            }

            // ── 3. Validate reserved names ────────────────────────────────────────
            var bundleIdError = ReservedNames.Enforce(req.BundleId);
            if (bundleIdError is not null)
            {
                Log(log, "ERROR", "validation.reserved", ("error", bundleIdError));
                WriteStderr(stderr, 1, bundleIdError);
                return 1;
            }
            var versionError = ReservedNames.Enforce(req.Version);
            if (versionError is not null)
            {
                Log(log, "ERROR", "validation.reserved", ("error", versionError));
                WriteStderr(stderr, 1, versionError);
                return 1;
            }

            // ── 4. Check for existing published version ────────────────────────────
            var bundleDir  = NasPaths.BundleDir(req.NasRoot, req.BundleId);
            var versionDir = NasPaths.VersionDir(req.NasRoot, req.BundleId, req.Version);

            string? existingGroupHash = null;
            if (File.Exists(NasPaths.PublishedJsonPath(req.NasRoot, req.BundleId, req.Version)))
            {
                var existingManifestPath = Path.Combine(versionDir, "manifest.json");
                if (File.Exists(existingManifestPath))
                {
                    var existingBytes    = await File.ReadAllBytesAsync(existingManifestPath, ct);
                    var existingManifest = ManifestSerializer.Deserialize(existingBytes);
                    existingGroupHash    = existingManifest?.GroupHash;
                }
                else
                {
                    // Orphaned state: published.json exists but no manifest.json -> treat as conflict
                    var msg = $"version already exists but manifest.json is missing: {versionDir}";
                    Log(log, "ERROR", "version.orphaned", ("versionDir", versionDir));
                    WriteStderr(stderr, 4, msg);
                    return 4;
                }
            }

            // ── 5. Set up draft directory ──────────────────────────────────────────
            var publishUuid = Guid.NewGuid();
            draftDir = NasPaths.DraftVersionDir(req.NasRoot, req.BundleId, req.Version, publishUuid);
            await DraftStager.CreateDraftDirAsync(draftDir);
            Log(log, "INFO ", "draft.created", ("draftDir", draftDir));

            // ── 6. Build payload (zip or raw) ──────────────────────────────────────
            // Respect explicit Container override; default to zip for non-chunked
            var useRaw = (req.Container ?? (req.Category == DataCategory.ChunkedHugeFile
                ? ContainerKind.None : ContainerKind.Zip)) == ContainerKind.None;

            BundleManifest manifest;
            if (useRaw)
                manifest = await BuildRawPayloadAsync(req, draftDir, log, ct);
            else
                manifest = await BuildZipPayloadAsync(req, draftDir, log, ct);

            FailureInjection.ThrowIfRequested(PublishFailurePoint.DraftZipWritten, req.FailAfter);

            // ── 6b. Idempotency / conflict check ────────────────────────────────────
            if (existingGroupHash is not null)
            {
                if (existingGroupHash == manifest.GroupHash)
                {
                    Log(log, "INFO ", "version.idempotent",
                        ("bundleId", req.BundleId), ("version", req.Version), ("groupHash", manifest.GroupHash));
                    await TryCleanupDraftAsync(draftDir, log);
                    draftDir = string.Empty;
                    return 0;
                }
                var conflictMsg = $"version already published with different content: {req.BundleId}/{req.Version}" +
                    $" (existing={existingGroupHash[..22]}... new={manifest.GroupHash[..22]}...)";
                Log(log, "ERROR", "version.conflict",
                    ("existing", existingGroupHash), ("new", manifest.GroupHash));
                WriteStderr(stderr, 4, conflictMsg);
                await TryCleanupDraftAsync(draftDir, log);
                draftDir = string.Empty;
                return 4;
            }

            // ── 7. Validate the manifest ────────────────────────────────────────────
            var validation = ManifestValidator.Validate(manifest);
            if (!validation.IsValid)
            {
                Log(log, "ERROR", "manifest.invalid", ("errors", string.Join("; ", validation.Errors)));
                WriteStderr(stderr, 1, $"manifest validation failed: {string.Join("; ", validation.Errors)}");
                await TryCleanupDraftAsync(draftDir, log);
                draftDir = string.Empty;
                return 1;
            }

            // ── 8. Write manifest.json to draft ────────────────────────────────────
            var manifestBytes    = ManifestSerializer.Serialize(manifest);
            var manifestDraftPath = Path.Combine(draftDir, "manifest.json");
            await File.WriteAllBytesAsync(manifestDraftPath, manifestBytes, ct);
            Log(log, "INFO ", "manifest.written", ("bytes", manifestBytes.Length));

            FailureInjection.ThrowIfRequested(PublishFailurePoint.DraftManifestWritten, req.FailAfter);

            // ── 9. Commit draft -> production ───────────────────────────────────────
            Directory.CreateDirectory(Path.GetDirectoryName(versionDir)!);
            try
            {
                await DraftStager.CommitAsync(draftDir, versionDir);
            }
            catch (IOException) when (Directory.Exists(versionDir))
            {
                // Another concurrent publisher won the rename race.
                await TryCleanupDraftAsync(draftDir, log);
                draftDir = string.Empty;

                var concurrentManifestPath = Path.Combine(versionDir, "manifest.json");
                if (File.Exists(concurrentManifestPath))
                {
                    var concurrentBytes    = await File.ReadAllBytesAsync(concurrentManifestPath, ct);
                    var concurrentManifest = ManifestSerializer.Deserialize(concurrentBytes);
                    if (concurrentManifest?.GroupHash == manifest.GroupHash)
                    {
                        Log(log, "INFO ", "version.idempotent.concurrent",
                            ("bundleId", req.BundleId), ("version", req.Version));
                        return 0;
                    }
                }
                var concMsg = $"version already published with different content: {req.BundleId}/{req.Version}";
                Log(log, "ERROR", "version.conflict.concurrent",
                    ("bundleId", req.BundleId), ("version", req.Version));
                WriteStderr(stderr, 4, concMsg);
                return 4;
            }
            draftDir = string.Empty; // draft has been moved; no cleanup needed
            Log(log, "INFO ", "draft.committed", ("versionDir", versionDir));

            // Clean up the now-empty draft bundle parent dir (best-effort).
            var draftBundleParent = Path.Combine(NasPaths.DraftDir(req.NasRoot), req.BundleId);
            try { if (Directory.Exists(draftBundleParent)) Directory.Delete(draftBundleParent, recursive: false); }
            catch { /* best effort: another concurrent publish may be using this dir */ }

            FailureInjection.ThrowIfRequested(PublishFailurePoint.DraftPublishedWritten, req.FailAfter);

            // ── 10. Write gate file (published.json) ────────────────────────────────
            await GateWriter.WriteAsync(
                versionDir, req.BundleId, req.Version, PublishedByBuilder.Build(), publishUuid, ct);
            Log(log, "INFO ", "gate.written");

            FailureInjection.ThrowIfRequested(PublishFailurePoint.BeforeLatestPointer, req.FailAfter);

            // ── 11. Update latest.json ──────────────────────────────────────────────
            if (!req.NoLatest)
            {
                await LatestPointerWriter.WriteAsync(bundleDir, req.BundleId, req.Version, ct);
                Log(log, "INFO ", "latest.written", ("version", req.Version));
            }

            FailureInjection.ThrowIfRequested(PublishFailurePoint.AfterLatestPointer, req.FailAfter);

            Log(log, "INFO ", "publish.done",
                ("bundleId", req.BundleId), ("version", req.Version));
            return 0;
        }
        catch (PublishAbortedException ex)
        {
            Log(log, "ERROR", "publish.aborted", ("reason", ex.Message));
            WriteStderr(stderr, 99, ex.Message);
            return 99;
        }
        catch (Exception ex)
        {
            Log(log, "ERROR", "publish.unhandled",
                ("type", ex.GetType().Name), ("message", ex.Message));
            WriteStderr(stderr, 99, $"{ex.GetType().Name}: {ex.Message}");
            if (!string.IsNullOrEmpty(draftDir))
                await TryCleanupDraftAsync(draftDir, log);
            return 99;
        }
    }

    // ── Zip payload builder ────────────────────────────────────────────────────────────────────

    private static async Task<BundleManifest> BuildZipPayloadAsync(
        PublishRequest req,
        string draftDir,
        StreamWriter log,
        CancellationToken ct)
    {
        // Enumerate and sort source files
        var sourceFiles = Directory
            .GetFiles(req.SourceDir, "*", SearchOption.AllDirectories)
            .Select(f => (
                SourcePath:   f,
                RelativePath: Path.GetRelativePath(req.SourceDir, f).Replace('\\', '/')
            ))
            .OrderBy(f => f.RelativePath, StringComparer.Ordinal)
            .ToList();

        Log(log, "INFO ", "source.scanned", ("count", sourceFiles.Count));

        // Hash files in parallel
        var semaphore   = new SemaphoreSlim(Math.Max(1, req.Parallel));
        var fileEntries = new FileEntry[sourceFiles.Count];

        var tasks = sourceFiles.Select(async (f, i) =>
        {
            await semaphore.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                long size;
                byte[] hashBytes;
                await using (var fs = new FileStream(f.SourcePath, FileMode.Open, FileAccess.Read,
                                 FileShare.Read, 65536, useAsync: true))
                {
                    size      = fs.Length;
                    hashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
                }
                var hash        = HashFormat.Format(hashBytes);
                var compression = DetermineCompression(req.Category,
                    Path.GetExtension(f.RelativePath));
                fileEntries[i] = new FileEntry(f.RelativePath, size, hash, compression);
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Build deterministic ZIP
        var zipPath = Path.Combine(draftDir, "bundle.zip");

        await using (var zipFile = new FileStream(zipPath, FileMode.Create, FileAccess.Write,
                         FileShare.None, 65536, useAsync: true))
        using (var zip = new ZipArchive(zipFile, ZipArchiveMode.Create, leaveOpen: false))
        {
            for (int i = 0; i < sourceFiles.Count; i++)
            {
                var fe    = fileEntries[i];
                var level = fe.CompressionMode == ManifestCompressionMode.Store
                    ? CompressionLevel.NoCompression
                    : CompressionLevel.Optimal;

                var entry = zip.CreateEntry(fe.RelativePath, level);
                entry.LastWriteTime      = ZipEpoch;
                entry.ExternalAttributes = 0;

                await using var entryStream  = entry.Open();
                await using var sourceStream = new FileStream(
                    sourceFiles[i].SourcePath, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 65536, useAsync: true);
                await sourceStream.CopyToAsync(entryStream, ct).ConfigureAwait(false);
            }
        }

        // Hash the archive
        byte[] archiveHashBytes;
        long   archiveSize;
        await using (var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read,
                         FileShare.Read, 65536, useAsync: true))
        {
            archiveSize      = fs.Length;
            archiveHashBytes = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        }
        var archiveSha256 = HashFormat.Format(archiveHashBytes);

        Log(log, "INFO ", "zip.built",
            ("archiveSize", archiveSize), ("archiveSha256", archiveSha256[..16] + "..."));

        return new BundleManifest
        {
            BundleId     = req.BundleId,
            Version      = req.Version,
            DataCategory = req.Category,
            Container    = ContainerKind.Zip,
            PublishedAt  = DateTimeOffset.UtcNow,
            GroupHash    = archiveSha256,
            TotalBytes   = fileEntries.Sum(f => f.Size),
            FileCount    = fileEntries.Length,
            Activation   = new ActivationDirective(req.ActivationMode, req.TargetPath),
            Archive      = new ArchiveInfo("bundle.zip", archiveSize, archiveSha256),
            Files        = fileEntries,
        };
    }

    // ── Raw (ChunkedHugeFile) payload builder ──────────────────────────────────────────────────

    private static async Task<BundleManifest> BuildRawPayloadAsync(
        PublishRequest req,
        string draftDir,
        StreamWriter log,
        CancellationToken ct)
    {
        var sourceFiles = Directory.GetFiles(req.SourceDir, "*", SearchOption.AllDirectories);
        if (sourceFiles.Length != 1)
            throw new InvalidOperationException(
                $"ChunkedHugeFile category requires exactly one source file; found {sourceFiles.Length}.");

        var sourcePath = sourceFiles[0];
        var fileName   = Path.GetFileName(sourcePath);
        var destPath   = Path.Combine(draftDir, fileName);

        var chunkSize   = (int)Math.Min(req.ChunkSize, int.MaxValue);
        var chunks      = new List<ChunkEntry>();
        var chunkBuffer = new byte[chunkSize];
        long offset     = 0;

        await using var srcStream  = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, useAsync: true);
        await using var destStream = new FileStream(destPath, FileMode.Create, FileAccess.Write,
            FileShare.None, 65536, useAsync: true);

        int bytesRead;
        while ((bytesRead = await srcStream.ReadAsync(chunkBuffer.AsMemory(0, chunkSize), ct)
                   .ConfigureAwait(false)) > 0)
        {
            var chunkData  = chunkBuffer.AsMemory(0, bytesRead);
            var chunkHash  = HashFormat.Format(SHA256.HashData(chunkData.Span));
            var chunkEntry = new ChunkEntry(chunks.Count, offset, bytesRead, chunkHash);
            chunks.Add(chunkEntry);
            offset += bytesRead;
            await destStream.WriteAsync(chunkData, ct).ConfigureAwait(false);
        }

        var fileSize  = offset;
        var groupHash = ManifestBuilder.ComputeMerkleRoot(
            chunks.Select(c => HashFormat.HexToBytes(c.Sha256)));

        Log(log, "INFO ", "raw.built",
            ("fileName", fileName), ("fileSize", fileSize), ("chunks", chunks.Count));

        return new BundleManifest
        {
            BundleId     = req.BundleId,
            Version      = req.Version,
            DataCategory = DataCategory.ChunkedHugeFile,
            Container    = ContainerKind.None,
            PublishedAt  = DateTimeOffset.UtcNow,
            GroupHash    = groupHash,
            TotalBytes   = fileSize,
            FileCount    = 1,
            Activation   = new ActivationDirective(req.ActivationMode, req.TargetPath),
            File         = new Manifest.FileInfo(fileName, fileSize),
            Chunks       = chunks,
        };
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private static ManifestCompressionMode DetermineCompression(DataCategory category, string ext) =>
        category switch
        {
            DataCategory.Config  => ManifestCompressionMode.Deflate,
            DataCategory.Dataset => ManifestCompressionMode.Deflate,
            _ => CompressedExtensions.Contains(ext)
                ? ManifestCompressionMode.Store
                : ManifestCompressionMode.Deflate,
        };

    private static async Task TryCleanupDraftAsync(string draftDir, StreamWriter log)
    {
        try
        {
            await DraftStager.CleanupDraftAsync(draftDir).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log(log, "WARN ", "draft.cleanup.failed", ("error", ex.Message));
        }
    }

    private static void WriteStderr(TextWriter? stderr, int code, string message)
    {
        stderr?.WriteLine($"ERROR [code={code}]: {message}");
        stderr?.Flush();
    }

    /// <summary>Writes a structured log line: <c>{timestamp:o} {level}  {event} {k}={v}...</c></summary>
    private static void Log(StreamWriter writer, string level, string @event,
        params (string Key, object? Value)[] fields)
    {
        var sb = new StringBuilder();
        sb.Append(DateTimeOffset.UtcNow.ToString("o"));
        sb.Append(' ');
        sb.Append(level.Length >= 5 ? level[..5] : level.PadRight(5));
        sb.Append("  ");
        sb.Append(@event);
        foreach (var (key, value) in fields)
        {
            sb.Append(' ');
            sb.Append(key);
            sb.Append('=');
            sb.Append(value);
        }
        writer.WriteLine(sb.ToString());
        writer.Flush();
    }
}