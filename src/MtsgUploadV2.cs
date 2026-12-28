using System.Text.Json;
using System.Security.Cryptography;

namespace MsSftp;

// Limits are bounded locally even if an authenticated server advertises more.
internal sealed record MtsgUploadCapabilities(bool Writable,long Maximum,int PartSize,int Workers,bool Downloadable=false,int DownloadWorkers=1)
{
    internal const long LocalMaximum=32L<<30;
    internal const int LocalPartMaximum=16<<20, LocalWorkers=8;
    internal static MtsgUploadCapabilities Parse(byte[] bytes)
    {
        try{
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            var v=doc.RootElement;MtsgUploadSpec.Unique(v);
            if(v.GetProperty("version").GetInt32()!=2)throw new IOException("Unsupported MTSG capability version.");
            bool writable=v.GetProperty("chunkedUpload").GetBoolean();
            long maximum=v.GetProperty("maxFileSize").GetInt64();
            long min=v.GetProperty("minPartSize").GetInt64(),max=v.GetProperty("maxPartSize").GetInt64();
            int workers=v.GetProperty("maxConcurrentRequests").GetInt32();
            if(maximum<=0||min<(1<<20)||min>LocalPartMaximum||max<min||workers<1)
                throw new IOException("Invalid MTSG capability limits.");
            bool downloadable=v.TryGetProperty("chunkedDownload",out var down)&&down.GetBoolean();
            int downWorkers=downloadable?v.GetProperty("maxDownloadConcurrentRequests").GetInt32():1;
            if(downWorkers<1)throw new IOException("Invalid MTSG download capability limits.");
            return new(writable,Math.Min(maximum,LocalMaximum),(int)Math.Min(max,Math.Max(min,8<<20)),Math.Min(workers,LocalWorkers),downloadable,Math.Min(downWorkers,LocalWorkers));
        }catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException){
            throw new IOException("Invalid MTSG capabilities.",ex);
        }
    }
}
internal sealed record MtsgUploadSpec(string Name,long Size,int PartSize,string SHA256)
{
    internal int Count=>checked((int)((Size+PartSize-1)/PartSize));
    internal long Offset(int index)=>index>=0&&index<Count?(long)index*PartSize:throw new ArgumentOutOfRangeException(nameof(index));
    internal int Length(int index)=>checked((int)Math.Min(PartSize,Size-Offset(index)));
    internal byte[] Json()=>JsonSerializer.SerializeToUtf8Bytes(new {name=Name,size=Size,partSize=PartSize,sha256=SHA256});
    internal static void Unique(JsonElement obj)
    {
        if(obj.ValueKind!=JsonValueKind.Object)throw new IOException("Invalid MTSG JSON object.");
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var p in obj.EnumerateObject())if(!seen.Add(p.Name))throw new IOException("Duplicate MTSG JSON property.");
    }
    internal MtsgUploadReceipt ParseReceipt(byte[] bytes,string? expectedId=null)
    {
        try{
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            var v=doc.RootElement;Unique(v);
            string id=v.GetProperty("id").GetString()??"";
            if(id.Length!=32||!id.All(c=>c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))||(expectedId!=null&&id!=expectedId))
                throw new IOException("Invalid MTSG session identity.");
            if(v.GetProperty("name").GetString()!=Name||v.GetProperty("size").GetInt64()!=Size||v.GetProperty("partSize").GetInt32()!=PartSize||
                !CryptographicOperations.FixedTimeEquals(MtsgRemote.Hex32(v.GetProperty("sha256").GetString()??""),MtsgRemote.Hex32(SHA256)))
                throw new IOException("MTSG session specification mismatch.");
            string state=v.GetProperty("state").GetString()??"";
            if(state is not ("open" or "verifying" or "committed" or "failed"))throw new IOException("Unknown MTSG session state.");
            var completed=new HashSet<int>();var list=v.GetProperty("completed");
            if(list.ValueKind!=JsonValueKind.Array||list.GetArrayLength()>Count)throw new IOException("Invalid MTSG part receipt.");
            foreach(var item in list.EnumerateArray()){
                int i=item.GetInt32();
                if(i<0||i>=Count||!completed.Add(i))throw new IOException("Invalid MTSG completed part.");
            }
            if(state=="committed"&&completed.Count!=Count)throw new IOException("Incomplete MTSG commit receipt.");
            return new(id,state,completed);
        }catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException){
            throw new IOException("Invalid MTSG receipt.",ex);
        }
    }
}
internal sealed record MtsgUploadReceipt(string Id,string State,HashSet<int> Completed)
{
    internal string Route=>"/v2/uploads/"+Id;
}
