using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Entry=MsSftp.MainForm.Entry;
namespace MsSftp;

internal static partial class SafeMove
{
    internal static SafeFileHandle PinShareItem(string path,bool directory,bool mutation=false,bool read=false)
    {
        string expected=SecurityHardening.ExtendedPath(path);
        if(!expected.StartsWith(@"\\?\UNC\",StringComparison.Ordinal))throw new IOException("Expected UNC");
        var h=Open(expected,read?0x80000080u:0x80u,mutation?5u:directory?3u:1u,IntPtr.Zero,3,0x02200000u,IntPtr.Zero);
        try{
            if(h.IsInvalid||!GetFileInformationByHandle(h,out var info))throw new Win32Exception(Marshal.GetLastWin32Error());
            string kind=directory?"directory":"file";
            if((info.Attributes&0x400)!=0)throw new IOException($"SMB [REPARSE] {kind}");
            if(((info.Attributes&16)!=0)!=directory)throw new IOException($"SMB [TYPE_CHANGED] {kind}");
            if(!directory&&info.Links!=1)throw new IOException($"SMB [LINK_COUNT] {info.Links}");
            if(info.IndexLow==0&&info.IndexHigh==0)throw new IOException($"SMB [ZERO_ID] {kind}");
            if(!string.Equals(ResolvedPath(h).TrimEnd('\\'),expected.TrimEnd('\\'),StringComparison.OrdinalIgnoreCase))
                throw new IOException($"SMB [FINAL_PATH_MISMATCH] {kind}");
            return h;
        }catch{h.Dispose();throw;}
    }
}

// Direct UNC access. Windows owns authentication and session lifetime.
internal sealed class SmbRemote:RemoteConnection
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,EntryPoint="CreateDirectoryW",SetLastError=true)]
    static extern bool Mkdir(string path,IntPtr security);
    readonly string root;
    readonly System.Collections.Concurrent.ConcurrentDictionary<string,SafeMove.Identity> staged=new(StringComparer.Ordinal);
    internal static string Root(LoginProfile p)
    {
        if(p.Port!=445)throw new ArgumentException("SMB: Port must be 445.");
        if(p.User!=""||p.Password!="")throw new ArgumentException("SMB: leave Username and Password blank.");
        if(p.Proxy!=null||p.KeyPath!=""||p.SecondaryHost!="")throw new ArgumentException("SMB: disable proxy, SSH key and secondary host.");
        if(
           Uri.CheckHostName(p.Host) is not (UriHostNameType.Dns or UriHostNameType.IPv4)||
           p.Host.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-'&&c!='.')||p.Host.EndsWith('.'))throw new ArgumentException("SMB: Primary Host must be a DNS name or IPv4 address.");
        if(
           !Valid(p.Root)||p.Root.EndsWith('$'))throw new ArgumentException("SMB: enter a single share name in Root, without slashes or trailing $.");
        return @"\\"+p.Host+@"\"+p.Root;
    }
    internal static bool Valid(string s)=>s.Length<=255&&MainForm.SafeWindowsName(s)&&!SecurityHardening.Suspicious(s);
    internal SmbRemote(LoginProfile p):base(p){root=Root(p);}
    string Full(string path){
        if(path=="/")return root;
        if(!path.StartsWith('/')||path.Split('/').Skip(1).Any(x=>!Valid(x)))throw new IOException("Unsafe SMB path");
        return root+path.Replace('/','\\');
    }
    static string Parent(string path)=>path[..Math.Max(1,path.LastIndexOf('/'))];
    sealed class Pins:IDisposable{
        internal readonly List<SafeFileHandle> Items=[];
        public void Dispose(){foreach(var item in Items)item.Dispose();}
    }
    internal Action<string>? Trace;
    T Watch<T>(string operation,Func<T> action){
        var elapsed=System.Diagnostics.Stopwatch.StartNew();
        using var timer=new System.Threading.Timer(_=>Trace?.Invoke($"SMB [{operation}] {elapsed.Elapsed.TotalSeconds:F0}s …"),null,5000,15000);
        try{return action();}
        catch(Exception ex) when(ex is IOException or Win32Exception or UnauthorizedAccessException){
            string code=ex is Win32Exception win?$"Win32={win.NativeErrorCode}":$"HRESULT=0x{ex.HResult:X8}";
            Trace?.Invoke($"SMB [{operation}] {code} {elapsed.ElapsedMilliseconds}ms · {ex.Message}");
            throw;
        }
        finally{if(elapsed.ElapsedMilliseconds>=1500)Trace?.Invoke($"SMB [{operation}] {elapsed.ElapsedMilliseconds}ms");}
    }
    Pins LockDirectory(string path){
        _=Full(path);
        var pins=new Pins();
        try{
            string p=root;pins.Items.Add(Watch("ROOT",()=>SafeMove.PinShareItem(p,true)));
            foreach(var part in path.Split('/',StringSplitOptions.RemoveEmptyEntries)){
                p+="\\"+part;pins.Items.Add(Watch("DIRECTORY",()=>SafeMove.PinShareItem(p,true)));
            }
            return pins;
        }catch{pins.Dispose();throw;}
    }
    internal override void CheckFolderPath(string path,bool directory,CancellationToken ct){
        ct.ThrowIfCancellationRequested();
        if(path=="/"&&!directory)throw new IOException("Invalid SMB root");
        using var pins=LockDirectory(directory?path:Parent(path));
        ct.ThrowIfCancellationRequested();
        if(!directory){using var file=SafeMove.PinShareItem(Full(path),false);}
    }
    public override (string Path,List<Entry> Entries) List(string path)=>Watch("LIST",()=>{
        using var pins=LockDirectory(path);
        return ReadPinned(path);
    });
    (string Path,List<Entry> Entries) ReadPinned(string path){
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows=new DirectoryInfo(Full(path)).EnumerateFileSystemInfos().Select(x=>{
            if(!Valid(x.Name)||!seen.Add(x.Name)||x.Attributes.HasFlag(FileAttributes.ReparsePoint))throw new IOException("Unsafe SMB listing");
            return new Entry(x.Name,Join(path,x.Name),x is DirectoryInfo,x is FileInfo f?f.Length:0,x is FileInfo,x.LastWriteTimeUtc);
        });
        return(path,Sort(path,rows));
    }
    protected override bool Exists(string path)=>List(Parent(path)).Entries.Any(x=>string.Equals(x.Path,path,StringComparison.OrdinalIgnoreCase));
    internal override void CreateFolder(string path,CancellationToken ct){
        using var pins=LockDirectory(Parent(path));ct.ThrowIfCancellationRequested();
        if(path=="/"||!Mkdir(Full(path),IntPtr.Zero))throw new Win32Exception(Marshal.GetLastWin32Error());
        using var created=LockDirectory(path);
    }
    internal SafeMove.Identity Capture(Entry e)=>Watch("CAPTURE",()=>CaptureCore(e));
    SafeMove.Identity CaptureCore(Entry e){
        using var pins=LockDirectory(Parent(e.Path));
        using var h=SafeMove.PinShareItem(Full(e.Path),e.Directory);
        var id=SafeMove.Identify(h);
        if((!e.Directory&&id.Size!=e.Size)||e.Modified is not {} time||id.LastWrite!=time.UtcDateTime.ToFileTimeUtc())throw new IOException("Refresh SMB listing");
        return id;
    }
    internal void Change(string path,bool directory,SafeMove.Identity expected,string? dest){
        Watch(dest==null?"DELETE":"RENAME",()=>{ChangeCore(path,directory,expected,dest);return true;});
    }
    void ChangeCore(string path,bool directory,SafeMove.Identity expected,string? dest){
        if(path=="/"||dest!=null&&(Parent(path)!=Parent(dest)||dest=="/"))throw new IOException("Invalid SMB operation");
        using var pins=LockDirectory(Parent(path));
        if(dest!=null&&ReadPinned(Parent(path)).Entries.Any(x=>string.Equals(x.Path,dest,StringComparison.OrdinalIgnoreCase)))throw new IOException("SMB destination exists");
        string source=Full(path);
        using(var h=SafeMove.PinShareItem(source,directory,true)){
            if(SafeMove.Identify(h)!=expected)throw new IOException("SMB source changed");
        }
        // Path-based System.IO retains a race with other writers. Trusted shares only.
        if(dest==null){if(directory)Directory.Delete(source,false);else File.Delete(source);}
        else if(directory)Directory.Move(source,Full(dest));else File.Move(source,Full(dest),false);
        var names=ReadPinned(Parent(path)).Entries.Select(x=>x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if(names.Contains(path)||dest!=null&&!names.Contains(dest))throw new IOException("SMB result uncertain. Refresh before retrying.");
        if(dest!=null){
            using var h=SafeMove.PinShareItem(Full(dest),directory);
            var id=SafeMove.Identify(h);
            if(id.Index!=expected.Index||id.Volume!=expected.Volume||id.Size!=expected.Size)throw new IOException("SMB rename identity uncertain");
        }
    }
    protected override void Upload(string local,string remote,Action<long> progress,CancellationToken ct){
        using var pins=LockDirectory(Parent(remote));
        using var input=SafeMove.OpenManagement(local,false,false,true);
        using var src=new FileStream(input,FileAccess.Read);
        using(var dst=Watch("CREATE",()=>new FileStream(Full(remote),FileMode.CreateNew,FileAccess.Write,FileShare.None))){
            Copy(src,dst,progress,ct);Watch("FLUSH",()=>{dst.Flush(true);return true;});
            staged[remote]=SafeMove.Identify(dst.SafeFileHandle);
        }
    }
    protected override void Move(string from,string to){
        if(!staged.TryRemove(from,out var id))throw new IOException("Unowned SMB temporary file");
        using var pins=LockDirectory(Parent(from));
        SafeMove.Identity closed;
        using(var h=SafeMove.PinShareItem(Full(from),false))closed=SafeMove.Identify(h);
        if(id.Volume!=closed.Volume||id.Index!=closed.Index||id.Size!=closed.Size||id.Created!=closed.Created)throw new IOException("SMB staging changed");
        Change(from,false,closed,to);
    }
    protected override void Delete(string path)=>throw new NotSupportedException();
    protected override FileStream Download(string remote,string local,Action<long> progress,CancellationToken ct,long expected){
        using var pins=LockDirectory(Parent(remote));
        using var h=Watch("OPEN_READ",()=>SafeMove.PinShareItem(Full(remote),false,read:true));
        using var input=new FileStream(h,FileAccess.Read,65536,false);
        using var output=new TransferBudget.Output(local,expected);
        Copy(input,output,progress,ct);output.Complete();return output.DetachCompleted();
    }
    internal override byte[] Preview(string remote,long expected,int limit,CancellationToken ct){
        using var pins=LockDirectory(Parent(remote));
        using var h=Watch("OPEN_READ",()=>SafeMove.PinShareItem(Full(remote),false,read:true));
        using var input=new FileStream(h,FileAccess.Read,65536,false);
        TransferBudget.ValidateLength(expected,input.Length);
        return QuickLook.Read(input,input.Length,limit,ct);
    }
}
