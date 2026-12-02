using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WeChatFileDock.Core;

// A pathname can be reused while an existing watcher still refers to the old
// directory. Read the volume and full 128-bit identifier through a short-lived
// shared handle; unavailable identity must never count as an equality match.
internal readonly record struct DirectoryIdentity(ulong VolumeSerialNumber,ulong FileIdLow,ulong FileIdHigh)
{
    public static bool TryRead(string path,out DirectoryIdentity identity)
    {
        identity=default;
        if(!OperatingSystem.IsWindows()) return false;
        try
        {
            // Zero desired access queries metadata only. Share all operations,
            // including rename/delete, and never create or truncate the directory.
            using var handle=CreateFileW(path,0,FileShare.ReadWrite|FileShare.Delete,
                0,3 /* OPEN_EXISTING */,0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */,0);
            if(handle.IsInvalid || !GetFileInformationByHandleEx(handle,18 /* FileIdInfo */,
                out var info,(uint)Marshal.SizeOf<FileIdInfo>())) return false;
            // Be conservative when a filesystem supplies no usable identifier.
            if(info.FileIdLow==0 && info.FileIdHigh==0) return false;
            identity=new(info.VolumeSerialNumber,info.FileIdLow,info.FileIdHigh);
            return true;
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // FILE_ID_INFO is an eight-byte volume serial followed by FILE_ID_128's
    // sixteen identifier bytes. Treating those bytes as two ulongs retains all
    // bits for equality; no interpretation or byte-order conversion is required.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true,SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string fileName,uint desiredAccess,FileShare shareMode,
        nint securityAttributes,uint creationDisposition,uint flagsAndAttributes,nint templateFile);

    [DllImport("kernel32.dll",ExactSpelling=true,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int informationClass,
        out FileIdInfo information,uint bufferSize);
}
