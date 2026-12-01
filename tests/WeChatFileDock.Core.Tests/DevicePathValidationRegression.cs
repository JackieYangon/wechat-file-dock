using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using WeChatFileDock.Core;

internal static class DevicePathValidationRegression
{
    public static Task LocalAliases()
    {
        RequireWindows();
        using var fixture=new OwnedDirectories();
        string source=fixture.Directory("Source Long Folder");
        string archive=fixture.Directory("Archive Long Folder");
        string nestedArchive=fixture.Directory("Source Long Folder", "Archive Nested Long Folder");
        string nestedSource=fixture.Directory("Archive Long Folder", "Source Nested Long Folder");
        foreach(var path in new[]{source,archive,nestedArchive,nestedSource})
            File.WriteAllText(Path.Combine(path,"identity-marker.txt"),fixture.Token);

        RejectOverlap(nestedArchive,source);
        RejectOverlap(archive,nestedSource);
        RejectOverlap(source,source);
        PathPolicy.Validate(archive,[Source(source)]);
        PathPolicy.Validate(Extended(archive),[Source(Extended(source))]);

        CheckAliasSet("extended-device",Extended);
        var aliases=new Dictionary<string,string>();
        foreach(var path in new[]{source,archive,nestedArchive,nestedSource})
        {
            var alias=ShortName(path);
            if(alias is null)
            {
                Console.WriteLine("SKIP optional 8.3 alias controls: no distinct alias is available; extended-device checks ran.");
                return Task.CompletedTask;
            }
            aliases.Add(path,alias);
        }
        CheckAliasSet("8.3",path=>aliases[path]);
        return Task.CompletedTask;

        void CheckAliasSet(string label,Func<string,string> alias)
        {
            foreach(var path in new[]{source,archive,nestedArchive,nestedSource})
                SameOwnedFile(Path.Combine(path,"identity-marker.txt"),Path.Combine(alias(path),"identity-marker.txt"),fixture.Token);
            var original=Source(source);
            var originalId=SourceIdentity.FromPath(original.Path);
            var aliasId=SourceIdentity.FromPath(alias(source));
            var normalizedAlias=PathPolicy.Normalize(alias(source));
            RejectOverlap(alias(nestedArchive),source);
            RejectOverlap(nestedArchive,alias(source));
            RejectOverlap(alias(archive),nestedSource);
            RejectOverlap(archive,alias(nestedSource));
            RejectOverlap(alias(source),source);
            Reject(()=>PathPolicy.Validate(archive,[original,new SourceFolder("nested",alias(nestedArchive),"owned fixture")]),"不能相同或互相包含");
            Require(original.Path==source && original.Id=="source","Validation mutated the source record.");
            Require(SourceIdentity.FromPath(source)==originalId && SourceIdentity.FromPath(alias(source))==aliasId &&
                PathPolicy.Normalize(alias(source))==normalizedAlias,"Validation changed stored-path/source-identity semantics.");
            Console.WriteLine($"PATH ALIASES {label}: 6 overlaps rejected after four same-file identity checks; no engine created/started.");
        }
    }

    public static Task NamespaceGrammar()
    {
        RequireWindows();
        // Pure namespace/comparison-key cases. Do not call filesystem validation
        // on these UNC names, configure a share, or claim an actual SMB test.
        foreach(var pair in new (string Plain,string Device)[]
        {
            (@"C:\",@"\\?\C:\"),
            (@"C:\safe\.local\资料 Interior Space",@"\\?\C:\safe\.local\资料 Interior Space"),
            (@"\\server.invalid\share",@"\\?\UNC\server.invalid\share"),
            (@"\\server.invalid\share\资料\child\",@"\\?\UNC\server.invalid\share\资料\child\")
        })
            Require(PathPolicy.OverlapComparisonKey(pair.Plain).Equals(PathPolicy.OverlapComparisonKey(pair.Device),StringComparison.OrdinalIgnoreCase),
                "A safe standard device alias did not share its overlap key.");
        string parent=PathPolicy.OverlapComparisonKey(@"\\server.invalid\share\folder");
        string child=PathPolicy.OverlapComparisonKey(@"\\?\UNC\server.invalid\share\folder\child");
        Require(PathPolicy.IsWithin(child,parent),"Device UNC nesting was not recognized.");
        Require(!PathPolicy.IsWithin(parent,child),"UNC descendant was treated as its ancestor.");
        Require(!PathPolicy.IsWithin(PathPolicy.OverlapComparisonKey(@"\\?\UNC\server.invalid\share-more\folder"),parent),"Different shares overlapped.");
        Require(!PathPolicy.IsWithin(PathPolicy.OverlapComparisonKey(@"\\?\UNC\server.invalid\share\folder-other"),parent),"A sibling name prefix overlapped.");

        foreach(var invalid in new[]
        {
            @"\\?\C:relative",@"\\?\UNC\server.invalid",@"\\?\UNC\server.invalid\",@"\\?\UNC\\share",
            @"\\?\C:\safe\.\child",@"\\?\C:\safe\..\child",@"\\?\C:\safe\child.",@"\\?\C:\safe\child ",
            @"\\?\C:\safe\child.\next",@"\\?\C:\safe\child \next",@"\\?\C:\safe/child",@"\\?\C:\safe\\child",
            @"\\?\C:\safe\CON",@"\\?\C:\safe\nul.txt",@"\\?\C:\safe\COM¹.txt",@"\\?\C:\safe\LPT9",
            @"\\?\C:\safe\name:stream",@"\\.\C:\safe",@"\??\C:\safe",@"//?/C:/safe",@"//./C:/safe",
            @"\\?\Volume{00000000-0000-0000-0000-000000000000}\safe",@"\\?\GLOBALROOT\Device\HarddiskVolume1\safe",@"\\.\pipe\wfd-test"
        }) Reject(()=>PathPolicy.OverlapComparisonKey(invalid),"此设备路径格式暂不支持");

        string ordinary=@"C:\wfd-identity-control",device=Extended(ordinary);
        Require(PathPolicy.Normalize(device)==device,"Global Normalize unexpectedly rewrote a device path.");
        Require(SourceIdentity.FromPath(ordinary)!=SourceIdentity.FromPath(device),"Global source identity was changed by an overlap-only fix.");
        Require(!PathPolicy.IsWithin(device,ordinary),"Global IsWithin semantics were changed by an overlap-only fix.");
        Console.WriteLine("PATH GRAMMAR: standard UNC aliases checked lexically; special device syntax rejected; no network access or special-name creation.");
        return Task.CompletedTask;
    }

    private static void RequireWindows()
    { if(!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Register device-path tests only on Windows; do not count a skip as pass."); }
    private static SourceFolder Source(string path)=>new("source",path,"owned alias fixture");
    private static string Extended(string path)=>path.StartsWith(@"\\",StringComparison.Ordinal) ? @"\\?\UNC\"+path[2..] : @"\\?\"+path;
    private static void RejectOverlap(string archive,string source)=>Reject(()=>PathPolicy.Validate(archive,[Source(source)]),"不能相同或互相包含");
    private static void Reject(Action action,string expected)
    {
        try { action(); }
        catch(ArgumentException ex)
        {
            Require(ex.Message.Contains(expected,StringComparison.Ordinal),"Unexpected rejection: "+ex.Message);
            return;
        }
        throw new Exception("An unsafe alias or unsupported device path was accepted.");
    }
    private static void Require(bool condition,string message) { if(!condition) throw new Exception(message); }
    private static string? ShortName(string path)
    {
        var buffer=new StringBuilder(32768);
        uint length=GetShortPathNameW(path,buffer,(uint)buffer.Capacity);
        if(length==0 || length>=buffer.Capacity) return null;
        string alias=buffer.ToString();
        return alias.Equals(path,StringComparison.OrdinalIgnoreCase) ? null : alias;
    }
    private static void SameOwnedFile(string original,string alias,string token)
    {
        using var first=File.OpenHandle(original,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        using var second=File.OpenHandle(alias,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        if(!GetFileInformationByHandle(first,out var a) || !GetFileInformationByHandle(second,out var b))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        Require(a.VolumeSerialNumber==b.VolumeSerialNumber && a.FileIndexHigh==b.FileIndexHigh && a.FileIndexLow==b.FileIndexLow &&
            File.ReadAllText(alias)==token,"The tested aliases were not proven to refer to the same owned marker file.");
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true,ExactSpelling=true)]
    private static extern uint GetShortPathNameW(string path,StringBuilder output,uint size);
    [DllImport("kernel32.dll",SetLastError=true,ExactSpelling=true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle,out HandleInfo info);
    [StructLayout(LayoutKind.Sequential)]
    private struct HandleInfo
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime,LastAccessTime,LastWriteTime;
        public uint VolumeSerialNumber,FileSizeHigh,FileSizeLow,NumberOfLinks,FileIndexHigh,FileIndexLow;
    }

    private sealed class OwnedDirectories : IDisposable
    {
        private readonly string _parent=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        public string Token { get; }=Guid.NewGuid().ToString("N");
        public string Root { get; }
        public OwnedDirectories()
        {
            PathPolicy.RejectLinks(_parent);
            Root=Path.Combine(_parent,"wechat-file-dock-device-alias-"+Guid.NewGuid().ToString("N"));
            if(System.IO.Directory.Exists(Root)) throw new IOException("Unexpected existing fixture.");
            System.IO.Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root,".fixture-owner"),Token);
        }
        public string Directory(params string[] components)
        {
            string path=Path.Combine(new[]{Root}.Concat(components).ToArray());
            System.IO.Directory.CreateDirectory(path);
            return path;
        }
        public void Dispose()
        {
            if(Path.GetDirectoryName(Path.GetFullPath(Root))!=_parent ||
                !Path.GetFileName(Root).StartsWith("wechat-file-dock-device-alias-",StringComparison.Ordinal) ||
                File.ReadAllText(Path.Combine(Root,".fixture-owner"))!=Token) throw new InvalidOperationException("Unsafe fixture cleanup.");
            PathPolicy.RejectLinks(Root);
            System.IO.Directory.Delete(Root,recursive:true);
        }
    }
}
