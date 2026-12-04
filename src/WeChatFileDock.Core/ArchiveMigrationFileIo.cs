using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
namespace WeChatFileDock.Core;

internal static class ArchiveMigrationFileIo
{
    internal static string Identity(SafeFileHandle handle)
    {
        if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("归档迁移目前需要 Windows 文件标识支持。");
        if(!GetFileInformationByHandle(handle,out var info)) throw new IOException("无法读取文件标识。",new Win32Exception(Marshal.GetLastWin32Error()));
        return $"{info.VolumeSerial:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }
    internal static async Task<(string Hash,long Size,string Identity)> InspectAsync(string path,CancellationToken ct)
    {
        PathPolicy.RejectLinks(path);
        await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return (Convert.ToHexString(await SHA256.HashDataAsync(input,ct)).ToLowerInvariant(),input.Length,Identity(input.SafeFileHandle));
    }
    internal static bool Exists(string path)
    {
        try
        {
            var attributes=File.GetAttributes(path);
            if((attributes & (FileAttributes.Directory|FileAttributes.ReparsePoint))!=0) throw new IOException("迁移文件路径指向目录或链接："+path);
            return true;
        }
        catch(FileNotFoundException) { return false; }
        catch(DirectoryNotFoundException) { return false; }
    }
    internal static void RequireAccessibleRoot(string root)
    {
        PathPolicy.RejectLinks(root);
        if(!Directory.Exists(root)) throw new IOException("归档目录暂不可用，请连接磁盘后再迁移："+root);
        // Force enumeration far enough to check access, without crawling unindexed user files.
        using var enumerator=Directory.EnumerateFileSystemEntries(root).GetEnumerator(); _=enumerator.MoveNext();
    }
    internal static async Task<bool> DeleteOwnedAsync(string path,string identity,string? hash,long size,CancellationToken ct)
    {
        if(!Exists(path)) return true;
        if(string.IsNullOrEmpty(identity)) return false;
        PathPolicy.RejectLinks(path);
        // Delete the verified open file, not a path that could be replaced between verification and File.Delete.
        using var handle=CreateFileW(path,0x80010000,1,IntPtr.Zero,3,0x80,IntPtr.Zero);
        if(handle.IsInvalid) throw new IOException("文件仍被占用，暂时保留副本。",new Win32Exception(Marshal.GetLastWin32Error()));
        if(Identity(handle)!=identity) return false;
        using var input=new FileStream(handle,FileAccess.Read,1024*1024,false);
        if(hash!=null && (input.Length!=size || Convert.ToHexString(await SHA256.HashDataAsync(input,ct)).ToLowerInvariant()!=hash)) return false;
        ct.ThrowIfCancellationRequested();
        var disposition=new FileDisposition { Delete=true };
        if(!SetFileInformationByHandle(handle,4,ref disposition,1)) throw new IOException("无法清理已迁移副本。",new Win32Exception(Marshal.GetLastWin32Error()));
        return true;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo
    {
        public uint Attributes,CreationLow,CreationHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,VolumeSerial,SizeHigh,SizeLow,Links,FileIndexHigh,FileIndexLow;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] public bool Delete; }
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out FileInfo info);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern SafeFileHandle CreateFileW(string name,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
    [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle,int infoClass,ref FileDisposition info,uint size);
}
