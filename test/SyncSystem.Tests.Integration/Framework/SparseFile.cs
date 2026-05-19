using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Helpers for creating and measuring NTFS sparse files.
/// On non-Windows platforms the helpers fall back to regular pre-allocated files.
/// </summary>
public static class SparseFile
{
    // ── P/Invoke ──────────────────────────────────────────────────────────────

    private const uint FSCTL_SET_SPARSE              = 0x000900C4;
    private const uint FSCTL_QUERY_ALLOCATED_RANGES  = 0x000940CF;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint           dwIoControlCode,
        IntPtr         lpInBuffer,
        uint           nInBufferSize,
        IntPtr         lpOutBuffer,
        uint           nOutBufferSize,
        out uint       lpBytesReturned,
        IntPtr         lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILE_ALLOCATED_RANGE_BUFFER
    {
        public long FileOffset;
        public long Length;
    }

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates a sparse file of <paramref name="sizeBytes"/> at <paramref name="path"/>.
    /// On NTFS the file is truly sparse (physical blocks allocated lazily).
    /// On non-Windows or non-NTFS volumes falls back to <see cref="FileStream.SetLength"/>.
    /// </summary>
    public static async Task CreateAsync(string path, long sizeBytes, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        if (OperatingSystem.IsWindows())
        {
            await using var fs = new FileStream(
                path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous);

            // Mark the file as sparse.
            using var handle = fs.SafeFileHandle;
            DeviceIoControl(handle, FSCTL_SET_SPARSE,
                IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

            // Pre-allocate the logical size (no physical blocks yet).
            fs.SetLength(sizeBytes);
            await fs.FlushAsync(ct);
        }
        else
        {
            await using var fs = new FileStream(
                path, FileMode.Create, FileAccess.ReadWrite, FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous);
            fs.SetLength(sizeBytes);
            await fs.FlushAsync(ct);
        }
    }

    /// <summary>
    /// Returns the actual number of allocated bytes for an NTFS sparse file.
    /// Falls back to the file length on non-Windows platforms.
    /// </summary>
    public static long GetSparseAllocatedSize(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileInfo(path).Length;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var handle = fs.SafeFileHandle;

        long fileLen = fs.Length;
        var  query   = new FILE_ALLOCATED_RANGE_BUFFER { FileOffset = 0, Length = fileLen };
        int  bufSize = Marshal.SizeOf<FILE_ALLOCATED_RANGE_BUFFER>();
        long total   = 0;

        var inPtr  = Marshal.AllocHGlobal(bufSize);
        var outPtr = Marshal.AllocHGlobal(bufSize * 64);
        try
        {
            Marshal.StructureToPtr(query, inPtr, false);
            while (true)
            {
                bool ok = DeviceIoControl(
                    handle,
                    FSCTL_QUERY_ALLOCATED_RANGES,
                    inPtr,  (uint)bufSize,
                    outPtr, (uint)(bufSize * 64),
                    out uint bytesReturned,
                    IntPtr.Zero);

                if (bytesReturned == 0) break;

                int count = (int)(bytesReturned / (uint)bufSize);
                for (int i = 0; i < count; i++)
                {
                    var range = Marshal.PtrToStructure<FILE_ALLOCATED_RANGE_BUFFER>(
                        outPtr + i * bufSize);
                    total += range.Length;
                }
                if (ok) break;   // all ranges returned in one call
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
            Marshal.FreeHGlobal(outPtr);
        }
        return total;
    }
}
