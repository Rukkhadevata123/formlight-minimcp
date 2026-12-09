using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MiniMcp.Services.Workspace;

internal static partial class ReadOnlyFile
{
    internal static async Task<byte[]> ReadAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var stream = OpenRead(path);
        if (stream.Length > maxBytes)
            throw new FileSizeLimitException(maxBytes);

        // Read one extra byte to detect growth after the length check.
        var buffer = new byte[maxBytes + 1];
        var count = 0;
        while (count < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(count), cancellationToken);
            if (read == 0)
                break;
            count += read;
        }

        return count <= maxBytes ? buffer[..count] : throw new FileSizeLimitException(maxBytes);
    }

    internal static FileStream OpenRead(string path)
    {
        return OperatingSystem.IsLinux() ? OpenLinux(path)
            : new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
    }

    private static FileStream OpenLinux(string path)
    {
        const int nonBlocking = 0x800;  // O_NONBLOCK prevents a FIFO from blocking open.
        const int noFollow = 0x20000;   // O_NOFOLLOW rejects a final symlink replaced after validation.
        const int closeOnExec = 0x80000;
        var descriptor = Open(path, nonBlocking | noFollow | closeOnExec, mode: 0);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw error switch
            {
                2 or 20 => new FileNotFoundException("File does not exist.", path),
                13 => new UnauthorizedAccessException("Access denied by the operating system."),
                _ => new IOException($"Cannot open a regular file (errno {error}).")
            };
        }

        var handle = new SafeFileHandle((IntPtr)descriptor, ownsHandle: true);
        try
        {
            const int emptyPath = 0x1000; // AT_EMPTY_PATH inspects the open descriptor.
            const uint type = 1;          // STATX_TYPE
            if (Statx(descriptor, "", emptyPath, type, out var status) != 0)
                throw new IOException($"Cannot inspect the open file (errno {Marshal.GetLastPInvokeError()}).");

            var isRegularFile = (status.Mask & type) != 0 && (status.Mode & 0xf000) == 0x8000;
            return isRegularFile
                ? new FileStream(handle, FileAccess.Read)
                : throw new IOException("Only regular files are supported.");
        }
        catch (EntryPointNotFoundException error)
        {
            handle.Dispose();
            throw new IOException("Reading regular files on Linux requires statx support.", error);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Open(string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Statx(int descriptor, string path, int flags, uint mask, out LinuxStatx status);

    // statx has a fixed 256-byte Linux UAPI layout across architectures.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
    }
}

internal sealed class FileSizeLimitException(int maxBytes) : IOException($"File exceeds the {maxBytes} byte limit.");
