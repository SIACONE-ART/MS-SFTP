using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MsSftp;

// Read and merge the latest trust store under the same lock for every workspace
// (including another process). A stale trust prompt cannot overwrite a new pin.
internal static class KnownHostStore
{
    static T Locked<T>(string dir,Func<Dictionary<string,string>,T> action)
    {
        string path=Path.Combine(dir,"known-hosts.json");
        string name="Local\\MS-SFTP-hosts-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(dir).ToUpperInvariant())));
        using var mutex=new Mutex(false,name);
        bool held=false;
        try{
            try{held=mutex.WaitOne(TimeSpan.FromSeconds(5));}catch(AbandonedMutexException){held=true;}
            if(!held)throw new IOException("Known hosts database is busy.");
            var pins=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            if(File.Exists(path)){
                if(new FileInfo(path).Length>1024*1024)throw new IOException("Known hosts file too large.");
                foreach(var item in JsonSerializer.Deserialize<Dictionary<string,string>>(File.ReadAllText(path))??throw new IOException("Invalid known hosts file.")){
                    if(string.IsNullOrEmpty(item.Value)||!pins.TryAdd(item.Key,item.Value))throw new IOException("Invalid known hosts file.");
                }
            }
            return action(pins);
        }finally{if(held)mutex.ReleaseMutex();}
    }
    internal static string Get(string dir,string key)=>Locked(dir,pins=>pins.GetValueOrDefault(key)??"");
    internal static void Confirm(string dir,string key,string fingerprint,bool persist)
    {
        Locked(dir,pins=>{
            if(string.IsNullOrEmpty(fingerprint))throw new IOException("Missing SSH host key.");
            if(pins.TryGetValue(key,out var existing)&&!string.Equals(existing,fingerprint,StringComparison.Ordinal))
                throw new IOException(I18n.T("工作區之間的 SSH Host Key 不一致，已拒絕連線。"));
            if(!persist||existing!=null)return false;
            pins.Add(key,fingerprint);
            Directory.CreateDirectory(dir);
            string path=Path.Combine(dir,"known-hosts.json"),tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try{File.WriteAllText(tmp,JsonSerializer.Serialize(pins));File.Move(tmp,path,true);}
            finally{if(File.Exists(tmp))File.Delete(tmp);}
            return true;
        });
    }
}
