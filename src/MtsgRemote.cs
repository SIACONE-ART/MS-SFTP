using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Entry = MsSftp.MainForm.Entry;

namespace MsSftp;

// MTSG v1 data API and negotiated v2 transfers. Data never falls back to TCP.
internal sealed class MtsgRemote : RemoteConnection
{
    internal const long MaximumFile = 1L << 30;
    const int ListingLimit = 1000, ListingBytes = 2 << 20;
    readonly HttpClient client;
    readonly Uri origin;
    readonly string token;
    internal string Backend {get;}="Native QUIC / HTTP/3";
    MtsgUploadCapabilities? uploadCapabilities;
    internal int UploadWorkers(int desired)=>uploadCapabilities is {Writable:true} caps?Math.Clamp(desired,1,caps.Workers):1;
    internal int DownloadWorkers(int desired)=>uploadCapabilities is {Downloadable:true} caps?Math.Clamp(desired,1,caps.DownloadWorkers):1;
    internal string DownloadMode=>uploadCapabilities is {Downloadable:true} caps?$"MTSG v2 · up to {caps.Maximum/1073741824.0:0.##} GiB / download":"MTSG v1 · 1 GiB / download";
    internal string UploadMode=>uploadCapabilities is {Writable:true} caps?$"MTSG v2 · up to {caps.Maximum/1073741824.0:0.##} GiB / upload":uploadCapabilities!=null?"MTSG v2 · read-only":"MTSG v1 · 1 GiB / file";
    static readonly Regex NamePattern = new(@"\A[a-zA-Z0-9][a-zA-Z0-9._ -]{0,119}\z", RegexOptions.CultureInvariant);
    internal static bool ValidName(string name) => NamePattern.IsMatch(name) &&
        !name.EndsWith('.') && !name.EndsWith(' ') && MainForm.SafeWindowsName(name) && !Regex.IsMatch(name.Split('.')[0].TrimEnd(),@"\A(?:COM|LPT)[0-9]\z",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    internal static string FileRoute(string path)
    {
        if(!path.StartsWith('/') || !ValidName(path[1..]))throw new IOException("MTSG requires a portable, single file name.");
        return "/v1/files/"+Uri.EscapeDataString(path[1..]);
    }
    internal static byte[] Hex32(string value)
    {
        if(value.Length!=64 || !value.All(Uri.IsHexDigit))throw new ArgumentException("MTSG requires a 64-hex certificate fingerprint and data token.");
        return Convert.FromHexString(value);
    }
    internal static bool PinMatches(X509Certificate? cert,byte[] pin,DateTime utc)
    {
        if(cert is null)return false;
        using var copy=X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
        return utc>=copy.NotBefore.ToUniversalTime() && utc<=copy.NotAfter.ToUniversalTime() &&
            CryptographicOperations.FixedTimeEquals(SHA256.HashData(copy.RawData),pin);
    }
    internal MtsgRemote(LoginProfile p,HttpMessageHandler? fixture=null,bool forceHelper=false):base(p)
    {
        if(p.Proxy!=null || p.Root.Length!=0 || p.SecondaryHost.Length!=0 || p.KeyPath.Length!=0)
            throw new ArgumentException("MTSG supports a direct HTTPS origin only.");
        var pin=Hex32(p.User); _=Hex32(p.Password);
        var host=p.Host.Trim();
        if(host.Length==0 || host.Length>255 || host.Any(c=>char.IsControl(c)||char.IsWhiteSpace(c)||"/\\@?#%".Contains(c)) ||
           Uri.CheckHostName(host.Trim('[',']'))==UriHostNameType.Unknown || p.Port is <1 or >65535)
            throw new ArgumentException("Invalid MTSG host or port.");
        origin=new UriBuilder("https",host.Trim('[',']'),p.Port).Uri;
        token=p.Password;
        if(fixture!=null){client=new HttpClient(fixture){Timeout=Timeout.InfiniteTimeSpan};return;}
        if(forceHelper||!OperatingSystem.IsWindowsVersionAtLeast(10,0,20348)||!QuicConnection.IsSupported){
            if(!File.Exists(MtsgQuicBridge.Executable))throw new PlatformNotSupportedException("MTSG QUIC helper is missing. Build or install MS-SFTP-MTSG-QUIC.exe next to MS-SFTP.exe. Other protocols remain available.");
            Backend="Go QUIC / HTTP/3";
            client=new HttpClient(new MtsgQuicBridge(pin)){Timeout=Timeout.InfiniteTimeSpan};
            return;
        }
        var handler=new SocketsHttpHandler {
            AllowAutoRedirect=false, UseProxy=false, UseCookies=false,
            AutomaticDecompression=DecompressionMethods.None, ConnectTimeout=TimeSpan.FromSeconds(10),
            MaxResponseHeadersLength=32,
            SslOptions=new SslClientAuthenticationOptions {
                EnabledSslProtocols=SslProtocols.Tls13,
                RemoteCertificateValidationCallback=(_,cert,_,_)=>PinMatches(cert,pin,DateTime.UtcNow)
            }
        };
        client=new HttpClient(handler){Timeout=Timeout.InfiniteTimeSpan};
    }
    HttpResponseMessage Request(HttpMethod method,string route,HttpStatusCode expected,CancellationToken ct,HttpContent? content=null,byte[]? digest=null,HttpStatusCode? alternate=null)
    {
        using var req=new HttpRequestMessage(method,new Uri(origin,route)){
            Version=HttpVersion.Version30,VersionPolicy=HttpVersionPolicy.RequestVersionExact,Content=content
        };
        req.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",token);
        if(digest!=null)req.Headers.Add("X-Content-SHA256",Convert.ToHexString(digest).ToLowerInvariant());
        var response=client.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct).GetAwaiter().GetResult();
        if(response.Version.Major!=3 || response.Content.Headers.ContentEncoding.Count!=0){
            response.Dispose();throw new MtsgProtocolException("MTSG response requires HTTP/3 and identity encoding.");
        }
        if(response.StatusCode!=expected&&response.StatusCode!=alternate){
            var code=response.StatusCode;response.Dispose();throw new MtsgProtocolException("MTSG request refused (HTTP "+(int)code+").");
        }
        return response;
    }
    sealed class MtsgProtocolException(string message):IOException(message) {}
    MtsgUploadCapabilities? ProbeUpload(CancellationToken ct)
    {
        using var stop=Deadline(ct,30);
        using var response=Request(HttpMethod.Get,"/v2/capabilities",HttpStatusCode.OK,stop.Token,alternate:HttpStatusCode.NotFound);
        var caps=response.StatusCode==HttpStatusCode.NotFound?null:MtsgUploadCapabilities.Parse(ReadBounded(response,16384,stop.Token));
        uploadCapabilities=caps;return caps;
    }
    static CancellationTokenSource Deadline(CancellationToken ct,int seconds)
    {
        var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);deadline.CancelAfter(TimeSpan.FromSeconds(seconds));return deadline;
    }
    static byte[] ReadBounded(HttpResponseMessage response,int limit,CancellationToken ct)
    {
        if(response.Content.Headers.ContentLength>limit)throw new IOException("MTSG response exceeds limit.");
        using var input=response.Content.ReadAsStreamAsync(ct).GetAwaiter().GetResult();
        using var output=new MemoryStream();byte[] buf=new byte[32*1024];
        while(true){int n=TransferBudget.ReadWithIdleTimeout(input,buf,ct);if(n==0)break;if(output.Length>limit-n)throw new IOException("MTSG response exceeds limit.");output.Write(buf,0,n);}
        TransferBudget.ValidateLength(response.Content.Headers.ContentLength??-1,output.Length);
        return output.ToArray();
    }
    internal static List<Entry> ParseListing(byte[] json)
    {
        if(json.Length>ListingBytes)throw new IOException("MTSG listing exceeds limit.");
        using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=8});
        if(doc.RootElement.ValueKind!=JsonValueKind.Array||doc.RootElement.GetArrayLength()>ListingLimit)throw new IOException("Invalid MTSG listing.");
        var seen=new HashSet<string>(StringComparer.OrdinalIgnoreCase); var rows=new List<Entry>();
        foreach(var el in doc.RootElement.EnumerateArray()){
            string name=el.GetProperty("name").GetString()??"";
            long size=el.GetProperty("size").GetInt64();
            if(!ValidName(name)||size<0||!seen.Add(name))throw new IOException("MTSG listing contains an unsafe or colliding name.");
            DateTimeOffset? modified=DateTimeOffset.TryParse(el.GetProperty("modified").GetString(),CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)?date:null;
            rows.Add(new(name,"/"+name,false,size,true,modified));
        }
        return rows;
    }
    public override (string Path,List<Entry> Entries) List(string path)=>ListCore(path,CancellationToken.None);
    (string Path,List<Entry> Entries) ListCore(string path,CancellationToken ct)
    {
        if(path!="/")throw new IOException("MTSG supports a flat file listing only.");
        using var stop=Deadline(ct,30);
        using var probe=Request(HttpMethod.Get,"/v1/probe",HttpStatusCode.NoContent,stop.Token);
        _=ProbeUpload(stop.Token);
        using var response=Request(HttpMethod.Get,"/v1/files",HttpStatusCode.OK,stop.Token);
        return("/",Sort("/",ParseListing(ReadBounded(response,ListingBytes,stop.Token))));
    }
    internal override List<Entry> FolderEntries(string path,CancellationToken ct)=>ListCore(path,ct).Entries;
    protected override bool Exists(string path)=>List("/").Entries.Any(x=>string.Equals(x.Path,path,StringComparison.OrdinalIgnoreCase));
    internal override void CreateFolder(string path,CancellationToken ct)=>throw new NotSupportedException("MTSG does not support folders.");
    protected override void Move(string from,string to)=>throw new NotSupportedException("MTSG does not support rename.");
    protected override void Delete(string path)=>throw new NotSupportedException("MTSG does not support delete.");
    protected override void Upload(string local,string remote,Action<long> progress,CancellationToken ct)=>throw new NotSupportedException("MTSG uses server-side atomic PUT.");
    protected override FileStream Download(string remote,string local,Action<long> progress,CancellationToken ct,long expected)
    {
        if(expected>MaximumFile)throw new IOException("MTSG file exceeds 1 GiB.");
        using var stop=Deadline(ct,1800);
        using var response=Request(HttpMethod.Get,FileRoute(remote),HttpStatusCode.OK,stop.Token);
        long length=response.Content.Headers.ContentLength??-1;
        if(length<0||length>MaximumFile||(expected>=0&&length!=expected))throw new IOException("MTSG download length is absent, changed or too large.");
        using var output=new TransferBudget.Output(local,length,length);
        using var input=response.Content.ReadAsStreamAsync(stop.Token).GetAwaiter().GetResult();
        Copy(input,output,progress,stop.Token);
        output.Complete();return output.DetachCompleted();
    }
    internal override byte[] Preview(string remote,long expected,int limit,CancellationToken ct)
    {
        QuickLook.CheckLength(expected,limit);
        using var stop=Deadline(ct,30);
        using var response=Request(HttpMethod.Get,FileRoute(remote),HttpStatusCode.OK,stop.Token);
        if(response.Content.Headers.ContentLength!=expected)throw new IOException("MTSG preview length changed.");
        return ReadBounded(response,limit,stop.Token);
    }
    // The MTSG server already stages, checks SHA-256 and atomically creates
    // the final name. The generic alternate-protocol rename flow cannot be used.
    public override void Transfer(string local,string remote,bool up,bool verify,TransferState state,CancellationToken ct,bool serverHash=false,bool autoHash=false,Func<ServerDigestUnavailable,bool,VerificationDecision>? chooseVerification=null,bool overwrite=false)
    {
        _=FileRoute(remote);
        if(overwrite)throw new IOException("MTSG never overwrites files.");
        if(!up){
            try{
                var capability=ProbeUpload(ct);
                if(capability is {Downloadable:true})DownloadV2(local,remote,state,capability,ct);
                else base.Transfer(local,remote,false,verify,state,ct,serverHash,autoHash,chooseVerification);
                return;
            }catch(Exception ex){state.RecordFailure(ex);throw;}
        }
        var w=state.Workers[0];bool dispatched=false,confirmed=false;
        try{
            using var stop=Deadline(ct,1800);var cancellation=stop.Token;
            var caps=ProbeUpload(cancellation);
            if(caps!=null){
                if(!caps.Writable)throw new IOException("MTSG service is read-only.");
                UploadV2(local,remote,state,caps,ct);return;
            }
            foreach(var worker in state.Workers.Skip(1))worker.Status="Idle";
            using var handle=SafeMove.OpenManagement(local,false,false,readData:true);
            using var input=new FileStream(handle,FileAccess.Read);
            var identity=SafeMove.Identify(handle);long size=identity.Size;
            if(size<0||size>MaximumFile)throw new IOException("MTSG file exceeds 1 GiB.");
            TransferBudget.CheckStreamingSelection([size]);
            state.Total=size;state.SetVerificationPhase(TransferPhase.LocalVerification,size);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[256*1024];int n;
            while((n=TransferBudget.ReadWithIdleTimeout(input,buffer,cancellation))!=0){
                cancellation.ThrowIfCancellationRequested();hash.AppendData(buffer,0,n);Interlocked.Add(ref state.VerificationDone,n);
            }
            if(input.Position!=size||SafeMove.Identify(handle)!=identity)throw new IOException("MTSG upload source changed.");
            byte[] digest=hash.GetHashAndReset();input.Position=0;
            state.SetPhase(TransferPhase.Uploading);w.Status="QUIC / HTTP/3";
            using var content=new SinglePutContent(input,size,bytes=>{Interlocked.Exchange(ref w.WireBytes,bytes);Interlocked.Exchange(ref w.InFlight,bytes);},cancellation);
            cancellation.ThrowIfCancellationRequested();dispatched=true;
            using var response=Request(HttpMethod.Put,FileRoute(remote),HttpStatusCode.Created,cancellation,content,digest);
            if(!response.Headers.TryGetValues("X-Content-SHA256",out var values)||values.Count()!=1||
                !CryptographicOperations.FixedTimeEquals(Hex32(values.Single()),digest)||SafeMove.Identify(handle)!=identity)
                throw new IOException("MTSG upload SHA-256 confirmation missing or mismatched.");
            confirmed=true;state.Completed=size;Interlocked.Exchange(ref w.InFlight,0);w.Status="Done";state.SetPhase(TransferPhase.Completed);
        }catch(Exception ex){
            state.RecordFailure(ex);w.Status=ct.IsCancellationRequested?"Cancelled":"Failed";
            if(dispatched&&!confirmed){state.SetPhase(TransferPhase.Incomplete);state.Report("MTSG PUT result unconfirmed; inspect remote destination before retrying. Source retained.",TransferEventKind.Cleanup);}
            throw;
        }
    }
    MtsgDownloadReceipt ReadDownloadReceipt(MtsgDownloadReceipt expected,MtsgUploadCapabilities caps,CancellationToken ct)
    {
        using var stop=Deadline(ct,30);
        using var response=Request(HttpMethod.Get,expected.Route,HttpStatusCode.OK,stop.Token);
        var actual=MtsgDownloadReceipt.Parse(ReadBounded(response,16384,stop.Token),expected.Name,caps);
        if(actual!=expected)throw new MtsgProtocolException("MTSG download identity changed.");
        return actual;
    }
    void DownloadV2(string local,string remote,TransferState state,MtsgUploadCapabilities caps,CancellationToken ct)
    {
        string temp=local+".ms-sftp-"+Guid.NewGuid().ToString("N")+".part";
        MtsgDownloadReceipt? receipt=null;
        FileStream? output=null;TransferBudget.Reservation? reservation=null;
        var commit=new CommitBoundary();bool committed=false;
        try{
            ct.ThrowIfCancellationRequested();
            FolderTransfer.CheckLocal(Path.GetDirectoryName(Path.GetFullPath(local))!,true);
            FolderTransfer.CheckLocalDestination(local,false,false);
            state.SetVerificationPhase(TransferPhase.ServerVerification,0);
            using(var stop=Deadline(ct,1800))
            using(var content=new ByteArrayContent(MtsgDownloadReceipt.RequestJson(remote[1..],caps.PartSize))){
                content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                using var response=Request(HttpMethod.Post,"/v2/downloads",HttpStatusCode.Created,stop.Token,content);
                receipt=MtsgDownloadReceipt.Parse(ReadBounded(response,16384,stop.Token),remote[1..],caps);
            }
            var source=receipt;
            long size=source.Size;state.Total=size;
            reservation=TransferBudget.Reserve(temp,size);
            output=SafeMove.OpenResumeFile(temp,true);output.SetLength(size);TransferBudget.CheckFloor(temp);
            var target=output;var gate=new object();
            state.SetPhase(TransferPhase.Downloading);
            foreach(var worker in state.Workers)worker.Status="Idle";
            SmallFileScheduler.RunAsync(source.Count,Math.Min(caps.DownloadWorkers,state.Workers.Length),ct,(slot,index,token)=>{
                var w=state.Workers[slot];int length=source.Length(index);byte[] data=new byte[length];
                for(int attempt=0;;attempt++){
                    token.ThrowIfCancellationRequested();w.Status="QUIC / HTTP/3";
                    try{
                        using var stop=Deadline(token,1800);
                        using var response=Request(HttpMethod.Get,$"{source.Route}/parts/{index}",HttpStatusCode.OK,stop.Token);
                        if(response.Content.Headers.ContentLength!=length)throw new MtsgProtocolException("MTSG part length mismatch.");
                        using var input=response.Content.ReadAsStreamAsync(stop.Token).GetAwaiter().GetResult();
                        int pos=0;
                        while(pos<length){
                            int n=TransferBudget.ReadWithIdleTimeout(input,data.AsMemory(pos),stop.Token);
                            if(n==0)throw new IOException("MTSG part truncated.");
                            pos+=n;Interlocked.Add(ref w.WireBytes,n);Interlocked.Exchange(ref w.InFlight,pos);
                            if(attempt>0)Interlocked.Add(ref state.RetryPayloadBytes,n);
                        }
                        byte[] extra=new byte[1];
                        if(TransferBudget.ReadWithIdleTimeout(input,extra,stop.Token)!=0)throw new MtsgProtocolException("MTSG part exceeds expected length.");
                        ConfirmDigest(response,SHA256.HashData(data));break;
                    }catch(Exception ex) when(attempt==0&&!token.IsCancellationRequested&&ex is (IOException or HttpRequestException or OperationCanceledException)&&ex is not MtsgProtocolException){
                        _=ReadDownloadReceipt(source,caps,token);
                        Interlocked.Increment(ref state.RetryAttempts);state.Report("MTSG download part "+index+": retrying pinned session.",TransferEventKind.Retry);
                    }finally{Interlocked.Exchange(ref w.InFlight,0);}
                }
                lock(gate){
                    token.ThrowIfCancellationRequested();target.Position=source.Offset(index);target.Write(data);TransferBudget.CheckFloor(temp);
                }
                Interlocked.Add(ref state.Completed,length);w.Status="Idle";return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            target.Flush(true);TransferBudget.ValidateLength(size,target.Length);
            state.SetVerificationPhase(TransferPhase.LocalVerification,size);
            target.Position=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer=new byte[256<<10];int read;
            while((read=TransferBudget.ReadWithIdleTimeout(target,buffer,ct))!=0){
                ct.ThrowIfCancellationRequested();hash.AppendData(buffer,0,read);Interlocked.Add(ref state.VerificationDone,read);
            }
            if(target.Position!=size||!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),Hex32(source.SHA256)))
                throw new MtsgProtocolException("MTSG whole-file SHA-256 mismatch; download not committed.");
            _=ReadDownloadReceipt(source,caps,ct);
            TransferBudget.CheckFloor(temp);
            using var zone=SecurityHardening.MarkPinnedDownload(temp,target);
            FolderTransfer.CheckLocalDestination(local,false,false);
            commit.Begin(ct);SafeMove.RenameManagement(target.SafeFileHandle,Path.GetFullPath(local),false);commit.Confirm();committed=true;
            foreach(var worker in state.Workers)worker.Status="Done";
            state.SetPhase(TransferPhase.Completed);
        }catch{
            foreach(var w in state.Workers){Interlocked.Exchange(ref w.InFlight,0);w.Status=ct.IsCancellationRequested?"Cancelled":"Failed";}
            throw;
        }finally{
            if(commit.Uncertain)CommitBoundary.ReportUncertain(state,local,temp);
            if(output!=null){
                if(!committed&&!commit.Started){
                    try{SafeMove.DeleteSource(output,CancellationToken.None);}
                    catch{state.Report("MTSG temporary download may remain: "+temp,TransferEventKind.Cleanup);}
                }
                output.Dispose();
            }
            reservation?.Dispose();
            if(receipt!=null){
                try{
                    using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    using var response=Request(HttpMethod.Delete,receipt.Route,HttpStatusCode.NoContent,cleanup.Token,alternate:HttpStatusCode.NotFound);
                }catch{state.Report("MTSG download session cleanup unconfirmed; server idle expiration required.",TransferEventKind.Cleanup);}
            }
        }
    }
    static void ConfirmDigest(HttpResponseMessage response,byte[] digest)
    {
        if(!response.Headers.TryGetValues("X-Content-SHA256",out var values)||values.Count()!=1||
            !CryptographicOperations.FixedTimeEquals(Hex32(values.Single()),digest))throw new MtsgProtocolException("MTSG SHA-256 confirmation missing or mismatched.");
    }
    MtsgUploadReceipt ReadReceipt(MtsgUploadSpec spec,string id,CancellationToken ct)
    {
        using var stop=Deadline(ct,30);
        using var response=Request(HttpMethod.Get,"/v2/uploads/"+id,HttpStatusCode.OK,stop.Token);
        return spec.ParseReceipt(ReadBounded(response,256<<10,stop.Token),id);
    }
    void UploadV2(string local,string remote,TransferState state,MtsgUploadCapabilities caps,CancellationToken ct)
    {
        string? id=null;bool createDispatched=false,commitDispatched=false,confirmed=false;
        using var handle=SafeMove.OpenManagement(local,false,false,readData:true);
        using var input=new FileStream(handle,FileAccess.Read);
        var identity=SafeMove.Identify(handle);long size=identity.Size;
        if(size<0||size>caps.Maximum)throw new IOException("MTSG file exceeds the negotiated upload limit.");
        TransferBudget.CheckStreamingSelection([size]);
        try{
            state.Total=size;state.SetVerificationPhase(TransferPhase.LocalVerification,size);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] scratch=new byte[256<<10];int n;
            while((n=TransferBudget.ReadWithIdleTimeout(input,scratch,ct))!=0){
                ct.ThrowIfCancellationRequested();hash.AppendData(scratch,0,n);Interlocked.Add(ref state.VerificationDone,n);
            }
            if(input.Position!=size||SafeMove.Identify(handle)!=identity)throw new IOException("MTSG upload source changed.");
            byte[] digest=hash.GetHashAndReset();
            var spec=new MtsgUploadSpec(remote[1..],size,caps.PartSize,Convert.ToHexString(digest).ToLowerInvariant());
            using(var stop=Deadline(ct,30))
            using(var content=new ByteArrayContent(spec.Json())){
                content.Headers.ContentType=new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                createDispatched=true;
                using var response=Request(HttpMethod.Post,"/v2/uploads",HttpStatusCode.Created,stop.Token,content);
                var receipt=spec.ParseReceipt(ReadBounded(response,256<<10,stop.Token));
                if(receipt.State!="open"||receipt.Completed.Count!=0)throw new IOException("Unexpected new MTSG session state.");
                id=receipt.Id;
            }
            string sessionId=id??throw new IOException("MTSG session identity absent.");
            state.SetPhase(TransferPhase.Uploading);
            int workers=Math.Min(caps.Workers,state.Workers.Length);
            var sourceGate=new object();
            foreach(var worker in state.Workers)worker.Status="Idle";
            SmallFileScheduler.RunAsync(spec.Count,workers,ct,(slot,index,token)=>{
                var w=state.Workers[slot];int length=spec.Length(index);
                byte[] part=new byte[length];
                // One pinned file handle; serialize only disk reads, never the network.
                lock(sourceGate){
                    input.Position=spec.Offset(index);int pos=0;
                    while(pos<length){
                        token.ThrowIfCancellationRequested();
                        int got=TransferBudget.ReadWithIdleTimeout(input,part.AsMemory(pos),token);
                        if(got==0)throw new IOException("MTSG source shortened.");
                        pos+=got;
                    }
                }
                byte[] partDigest=SHA256.HashData(part);
                for(int attempt=0;;attempt++){
                    token.ThrowIfCancellationRequested();
                    long previous=0,retryPrevious=0;w.Status="QUIC / HTTP/3";
                    try{
                        using var stop=Deadline(token,1800);
                        using var body=new MemoryStream(part,writable:false);
                        using var content=new SinglePutContent(body,length,bytes=>{
                            Interlocked.Add(ref w.WireBytes,bytes-previous);previous=bytes;
                            Interlocked.Exchange(ref w.InFlight,bytes);
                            if(attempt>0)Interlocked.Add(ref state.RetryPayloadBytes,bytes-retryPrevious);
                            retryPrevious=bytes;
                        },stop.Token);
                        using var response=Request(HttpMethod.Put,$"/v2/uploads/{sessionId}/parts/{index}",HttpStatusCode.NoContent,stop.Token,content,partDigest);
                        ConfirmDigest(response,partDigest);break;
                    }catch(Exception ex) when(attempt==0&&!token.IsCancellationRequested&&ex is (IOException or HttpRequestException or OperationCanceledException)&&ex is not MtsgProtocolException){
                        // Query the same session before a bounded identical replay.
                        var receipt=ReadReceipt(spec,sessionId,token);
                        if(receipt.State!="open")throw new IOException("MTSG session is no longer open.",ex);
                        // Replay even if listed as completed: obtain the server's per-part digest.
                        Interlocked.Increment(ref state.RetryAttempts);
                        state.Report("MTSG part "+index+": retrying identical content.",TransferEventKind.Retry);
                    }finally{Interlocked.Exchange(ref w.InFlight,0);}
                }
                Interlocked.Add(ref state.Completed,length);w.Status="Idle";return Task.CompletedTask;
            }).GetAwaiter().GetResult();
            ct.ThrowIfCancellationRequested();
            if(SafeMove.Identify(handle)!=identity)throw new IOException("MTSG upload source changed.");
            state.SetVerificationPhase(TransferPhase.ServerVerification,size);
            try{
                using var stop=Deadline(ct,1800);
                using var content=new ByteArrayContent([]);
                commitDispatched=true;
                using var response=Request(HttpMethod.Post,"/v2/uploads/"+sessionId+"/commit",HttpStatusCode.Created,stop.Token,content,alternate:HttpStatusCode.OK);
                ConfirmDigest(response,digest);
                var receipt=spec.ParseReceipt(ReadBounded(response,256<<10,stop.Token),sessionId);
                if(receipt.State!="committed")throw new MtsgProtocolException("MTSG commit not confirmed.");
            }catch(Exception ex) when(!ct.IsCancellationRequested&&ex is (IOException or HttpRequestException or OperationCanceledException)&&ex is not MtsgProtocolException){
                // No blind commit replay. A matching committed receipt is the only recovery.
                var receipt=ReadReceipt(spec,sessionId,ct);
                if(receipt.State!="committed")throw new IOException("MTSG commit result unconfirmed.",ex);
            }
            if(SafeMove.Identify(handle)!=identity)throw new IOException("MTSG upload source changed.");
            confirmed=true;Interlocked.Exchange(ref state.VerificationDone,size);
            foreach(var worker in state.Workers)worker.Status="Done";
            state.SetPhase(TransferPhase.Completed);
        }catch{
            foreach(var worker in state.Workers){Interlocked.Exchange(ref worker.InFlight,0);worker.Status=ct.IsCancellationRequested?"Cancelled":"Failed";}
            if(id!=null&&!commitDispatched){
                try{
                    using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(8));
                    using var response=Request(HttpMethod.Delete,"/v2/uploads/"+id,HttpStatusCode.NoContent,cleanup.Token,alternate:HttpStatusCode.NotFound);
                }catch{state.Report("MTSG session cleanup unconfirmed; server idle expiration required.",TransferEventKind.Cleanup);}
            }else if(commitDispatched&&!confirmed){
                state.SetPhase(TransferPhase.Incomplete);
                state.Report("MTSG commit result unconfirmed; inspect remote destination before retrying. Source retained.",TransferEventKind.Cleanup);
            }else if(createDispatched){
                state.Report("MTSG session creation unconfirmed; any orphan expires on the server.",TransferEventKind.Cleanup);
            }
            throw;
        }
    }
    sealed class SinglePutContent(Stream source,long length,Action<long> progress,CancellationToken cancellation):HttpContent
    {
        int started;
        protected override bool TryComputeLength(out long size){size=length;return true;}
        protected override Task SerializeToStreamAsync(Stream stream,TransportContext? context)=>SerializeToStreamAsync(stream,context,cancellation);
        protected override async Task SerializeToStreamAsync(Stream stream,TransportContext? context,CancellationToken ct)
        {
            if(Interlocked.Exchange(ref started,1)!=0)throw new IOException("MTSG PUT replay refused.");
            using var linked=CancellationTokenSource.CreateLinkedTokenSource(ct,cancellation);byte[] buf=new byte[256*1024];long total=0;
            while(total<length){
                using var idle=Deadline(linked.Token,60);
                int n=await source.ReadAsync(buf.AsMemory(0,(int)Math.Min(buf.Length,length-total)),idle.Token).ConfigureAwait(false);
                if(n==0)throw new IOException("MTSG upload source shortened.");
                await stream.WriteAsync(buf.AsMemory(0,n),idle.Token).ConfigureAwait(false);total+=n;progress(total);
            }
        }
    }
    public override void Dispose()=>client.Dispose();
}
