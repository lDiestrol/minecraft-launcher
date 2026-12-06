using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Launcher.Infrastructure.Persistence;
using Microsoft.Win32.SafeHandles;

namespace Launcher.Infrastructure.Updates;

// Pin directory objects, not merely strings. No DELETE sharing: checked ancestors cannot be renamed
// into a junction while the managed SDK call is using them. This does not freeze ACLs or free space.
internal sealed class UpdatePathLease : IDisposable
{
    private readonly List<IDisposable> _handles = [];
    private readonly HashSet<string> _directories = new(StringComparer.OrdinalIgnoreCase);

    internal void Add(IDisposable handle) => _handles.Add(handle);

    internal void PinDirectory(string path)
    {
        string? directory = path;
        while (directory is not null)
        {
            if (_directories.Add(directory)) Add(Open(directory, directory: true));
            directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));
        }
    }

    internal void PinFile(string path) => Add(OpenFile(path));
    internal static IDisposable OpenFile(string path) => Open(path, directory: false);

    // Keep the verified object immutable until SDK download/dispatch has finished. In particular,
    // SDK 1.2.161's best-effort Squirrel.exe extraction must not overwrite our trusted updater.
    internal static FileStream OpenLockedRead(string path) =>
        new(Open(path, directory: false, share: 1), FileAccess.Read);

    private static SafeFileHandle Open(string path, bool directory, uint share = 3)
    {
        StoragePathPolicy.EnsureNoReparsePoints(path);
        // Metadata-only access does not reliably exclude rename. Request LIST_DIRECTORY on
        // directories and GENERIC_READ on files; allow SDK in-place Update.exe writes, not delete.
        SafeFileHandle handle = CreateFile(path, directory ? 0x81u : 0x80000000u, share, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out FileInformation info))
                throw new IOException("Cannot pin update path.", new Win32Exception(Marshal.GetLastWin32Error()));
            if ((info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory ||
                !directory && info.Links != 1) throw new IOException("Unsafe update filesystem object.");
            StringBuilder final = new(32768);
            uint length = GetFinalPathNameByHandle(handle, final, final.Capacity, 0);
            if (length == 0 || length >= final.Capacity ||
                !final.ToString().Equals(@"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Update path resolves to another object namespace.");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        for (int index = _handles.Count - 1; index >= 0; index--) _handles[index].Dispose();
        _handles.Clear();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public global::System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int length, uint flags);
}
