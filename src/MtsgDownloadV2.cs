using System.Text.Json;
namespace MsSftp;

internal sealed record MtsgDownloadReceipt(string Id,string Name,long Size,int PartSize,string SHA256)
{
    internal string Route=>"/v2/downloads/"+Id;
    internal int Count=>checked((int)((Size+PartSize-1)/PartSize));
    internal long Offset(int index)=>index>=0&&index<Count?(long)index*PartSize:throw new ArgumentOutOfRangeException(nameof(index));
    internal int Length(int index)=>checked((int)Math.Min(PartSize,Size-Offset(index)));
    internal static byte[] RequestJson(string name,int partSize)=>JsonSerializer.SerializeToUtf8Bytes(new {name,partSize});
    internal static MtsgDownloadReceipt Parse(byte[] bytes,string name,MtsgUploadCapabilities caps)
    {
        try{
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=8});
            var v=doc.RootElement;MtsgUploadSpec.Unique(v);
            string id=v.GetProperty("id").GetString()??"";
            string actual=v.GetProperty("name").GetString()??"";
            long size=v.GetProperty("size").GetInt64();
            int chunk=v.GetProperty("partSize").GetInt32();
            string digest=v.GetProperty("sha256").GetString()??"";
            if(!caps.Downloadable||id.Length!=32||!id.All(c=>c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))||
                actual!=name||!MtsgRemote.ValidName(actual)||size<0||size>caps.Maximum||chunk!=caps.PartSize||v.GetProperty("state").GetString()!="open")
                throw new IOException("Invalid MTSG download session.");
            _=MtsgRemote.Hex32(digest);
            return new(id,actual,size,chunk,digest.ToLowerInvariant());
        }catch(Exception ex) when(ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException or ArgumentException){
            throw new IOException("Invalid MTSG download receipt.",ex);
        }
    }
}
