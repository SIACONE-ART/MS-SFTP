using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace MsSftp;

// User-mode Go QUIC transport for systems where System.Net.Quic is unavailable.
// No secrets in arguments/environment, no localhost service, no shell or elevation.
internal sealed class MtsgQuicBridge(byte[] pin) : HttpMessageHandler
{
    internal const string FileName="MS-SFTP-MTSG-QUIC.exe";
    internal static string Executable=>ResolveExecutable(AppContext.BaseDirectory);
    internal static string ResolveExecutable(string baseDirectory)
    {
        var dir=new DirectoryInfo(baseDirectory);
        if(dir.Name.Equals("core",StringComparison.OrdinalIgnoreCase) &&
            File.Exists(Path.Combine(dir.FullName,".ms-sftp-layout")) && dir.Parent is { } parent)
            return Path.Combine(parent.FullName,"bin",FileName);
        return Path.Combine(dir.FullName,FileName);
    }
    internal static string ExpectedVersion=>"MS-SFTP-MTSG-QUIC "+typeof(MtsgQuicBridge).Assembly.GetName().Version+" IPC=1 API=v1,v2 DIAG=1";
    internal static bool MatchesVersion(string version)=>string.Equals(version.TrimEnd('\r'),ExpectedVersion,StringComparison.Ordinal);
    readonly SemaphoreSlim versionGate=new(1,1);
    bool versionVerified;
    static MtsgHelperException Failure(string code)=>new($"MTSG QUIC helper [{code}]: "+I18n.T("MTSG_QUIC_"+code));
    async Task VerifyVersion(CancellationToken ct)
    {
        await versionGate.WaitAsync(ct).ConfigureAwait(false);
        try{
            if(versionVerified)return;
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            using var p=Start("--version");
            using var stop=deadline.Token.Register(()=>Stop(p));
            var diagnostic=Diagnostic(p.StandardError.BaseStream);
            try{
                p.StandardInput.Close();
                var line=await Header(p.StandardOutput.BaseStream,diagnostic,deadline.Token).ConfigureAwait(false);
                await p.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                if(p.ExitCode!=0||!MatchesVersion(Encoding.ASCII.GetString(line)))
                    throw Failure("HELPER_VERSION_MISMATCH");
                versionVerified=true;
            }catch(MtsgHelperException){throw Failure("HELPER_VERSION_MISMATCH");}
            catch(OperationCanceledException) when(!ct.IsCancellationRequested){throw Failure("HELPER_VERSION_MISMATCH");}
            finally{Stop(p);}
        }finally{versionGate.Release();}
    }
    static void Stop(Process p){try{if(!p.HasExited)p.Kill();}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}}
    // Read stderr concurrently so a helper cannot stall stdout by filling
    // its error pipe. Keep at most the first line and only trust known codes.
    static async Task<string> Diagnostic(Stream stderr)
    {
        byte[] buffer = new byte[256];
        var line = new StringBuilder(64);
        bool complete = false, tooLong = false;
        try
        {
            for (int n; (n = await stderr.ReadAsync(buffer).ConfigureAwait(false)) > 0;)
                for (int i = 0; !complete && i < n; i++)
                {
                    if (buffer[i] == 10) complete = true;
                    else if (line.Length < 96) line.Append((char)buffer[i]);
                    else tooLong = true;
                }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return ""; }
        return complete && !tooLong ? line.ToString().TrimEnd('\r') : "";
    }

    internal static MtsgHelperException Explain(string line)
    {
        const string prefix = "MTSG-DIAG ";
        var code = line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : "";
        string message = code switch
        {
            "REQUEST_FORMAT" => "Invalid UTF-8 JSON input.",
            "REQUEST_URL" => "Expected an HTTPS MTSG endpoint.",
            "REQUEST_PIN" => "Expected a 64-digit hexadecimal certificate fingerprint.",
            "REQUEST_TOKEN" => "Expected a 64-digit hexadecimal Data Token.",
            "REQUEST_ROUTE" => "This helper does not support the requested MTSG route. Check the helper version.",
            "REQUEST_BODY" => "Invalid request body, length or digest.",
            "DNS_FAILED" => "Could not resolve the server name.",
            "QUIC_HANDSHAKE_TIMEOUT" => "QUIC handshake timed out. Check the server UDP listener, firewall and NAT.",
            "QUIC_TIMEOUT" => "The QUIC request timed out.",
            "QUIC_VERSION" => "No compatible QUIC version.",
            "QUIC_TRANSPORT" => "QUIC transport failed. Check UDP reachability.",
            "UDP_REFUSED" => "The destination refused the UDP connection.",
            "TLS_FAILED" => "TLS handshake failed.",
            "TLS_NO_CERT" => "The peer did not send a certificate.",
            "TLS_CERT_DATE" => "Check the certificate validity and system clock.",
            "TLS_PIN_MISMATCH" => "The server certificate differs from the configured fingerprint. Verify it with the server administrator.",
            "TCP_REFUSED" => "The server refused the TCP pairing connection.",
            "TCP_TIMEOUT" => "The TCP pairing request timed out.",
            "TCP_TRANSPORT" => "The TCP pairing connection failed.",
            "RESPONSE_PROTOCOL" => "Unexpected response protocol or encoding.",
            "RESPONSE_SIZE" => "The response exceeded its size limit.",
            "RESPONSE_RANGE" => "The server returned an unexpected byte interval.",
            "RESPONSE_STREAM" => "The transfer stream ended early or had an invalid length.",
            _ => ""
        };
        return message.Length == 0
            ? Failure("UNKNOWN_FAILURE")
            : Failure(code);
    }

    static async Task<byte[]> Header(Stream stream,Task<string> diagnostic,CancellationToken ct)
    {
        using var data=new MemoryStream();byte[] b=new byte[1];
        while(data.Length<8192){
            if(await stream.ReadAsync(b.AsMemory(),ct).ConfigureAwait(false)==0){
                ct.ThrowIfCancellationRequested();
                throw Explain(await diagnostic.WaitAsync(ct).ConfigureAwait(false));
            }
            if(b[0]==10)return data.ToArray();data.WriteByte(b[0]);
        }
        throw new MtsgHelperException("MTSG QUIC helper header exceeds limit.");
    }
    static Process Start(string? argument=null)
    {
        var executable=Executable;
        if(!File.Exists(executable))throw Failure("HELPER_MISSING");
        var start=new ProcessStartInfo(executable){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            WorkingDirectory=Path.GetDirectoryName(executable)!
        };
        if(argument!=null)start.ArgumentList.Add(argument);
        try { return Process.Start(start) ?? throw Failure("HELPER_START_FAILED"); }
        catch (Win32Exception ex)
        {
            throw Failure(ex.NativeErrorCode switch
            {
                2 or 3 => "HELPER_MISSING",
                193 or 216 => "HELPER_ARCHITECTURE",
                5 => "HELPER_ACCESS_DENIED",
                _ => "HELPER_START_FAILED"
            });
        }
    }
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        await VerifyVersion(ct).ConfigureAwait(false);
        var p=Start();
        Task<string> diagnostic=Diagnostic(p.StandardError.BaseStream);
        Task? upload=null;bool handedOff=false;
        try{
            using var stop=ct.Register(()=>Stop(p));
            var stdin=p.StandardInput.BaseStream;var stdout=p.StandardOutput.BaseStream;
            long length=request.Content?.Headers.ContentLength??0;
            string digest=request.Headers.TryGetValues("X-Content-SHA256",out var values)?values.Single():"";
            var meta=JsonSerializer.SerializeToUtf8Bytes(new {
                URL=request.RequestUri!.AbsoluteUri,Method=request.Method.Method,
                Token=request.Headers.Authorization?.Parameter??"",Pin=Convert.ToHexString(pin),Digest=digest,Length=length,Range=request.Headers.Range?.ToString()??""
            });
            if(meta.Length>=8191)throw new IOException("MTSG QUIC request header exceeds limit.");
            await stdin.WriteAsync(meta,ct).ConfigureAwait(false);
            await stdin.WriteAsync(new byte[]{10},ct).ConfigureAwait(false);
            async Task WriteBody(){
                try{if(request.Content!=null)await request.Content.CopyToAsync(stdin,ct).ConfigureAwait(false);}
                catch{Stop(p);throw;}
                finally{stdin.Dispose();}
            }
            // Read concurrently: a server can reject a PUT before receiving its body.
            upload=WriteBody();
            using var json=JsonDocument.Parse(await Header(stdout,diagnostic,ct).ConfigureAwait(false));
            var root=json.RootElement;
            int status=root.GetProperty("Status").GetInt32();
            long responseLength=root.GetProperty("Length").GetInt64();
            if(status is <100 or >599||responseLength is < -1 or > MtsgRemote.MaximumFile)throw new IOException("Invalid MTSG QUIC helper response.");
            if(status>=200&&status<300)await upload.ConfigureAwait(false);
            else {Stop(p);try{await upload.ConfigureAwait(false);}catch{}}
            // Error bodies are never consumed by MtsgRemote.
            bool pairing=request.Method==HttpMethod.Post&&request.RequestUri!.AbsolutePath is ("/v1/pair/request" or "/v1/pair/result");
            var response=new HttpResponseMessage((HttpStatusCode)status){Version=pairing?HttpVersion.Version11:HttpVersion.Version30,Content=new StreamContent(new ChildStream(p,stdout,diagnostic))};
            if(responseLength>=0)response.Content.Headers.ContentLength=responseLength;
            string? hash=root.GetProperty("Digest").GetString();
            if(!string.IsNullOrEmpty(hash)){_=MtsgRemote.Hex32(hash);response.Headers.Add("X-Content-SHA256",hash);}
            if(root.TryGetProperty("ContentRange",out var contentRange))
                response.Content.Headers.ContentRange=System.Net.Http.Headers.ContentRangeHeaderValue.Parse(contentRange.GetString()!);
            if(request.Headers.Range!=null && (status==200 || status==206 && response.Content.Headers.ContentRange==null))
                throw new IOException("MTSG helper did not confirm the requested range.");
            handedOff=true;return response;
        }finally{
            if(!handedOff){Stop(p);if(upload!=null)try{await upload.ConfigureAwait(false);}catch{}p.Dispose();}
        }
    }
    sealed class ChildStream(Process process,Stream pipe,Task<string> diagnostic):Stream
    {
        bool disposed;
        public override bool CanRead=>!disposed;public override bool CanSeek=>false;public override bool CanWrite=>false;
        public override long Length=>throw new NotSupportedException();
        public override long Position{get=>throw new NotSupportedException();set=>throw new NotSupportedException();}
        public override int Read(byte[] b,int offset,int count)=>ReadAsync(b.AsMemory(offset,count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] b,int offset,int count,CancellationToken ct)=>ReadAsync(b.AsMemory(offset,count),ct).AsTask();
        public override async ValueTask<int> ReadAsync(Memory<byte> b,CancellationToken ct=default)
        {
            if(b.IsEmpty)return 0;
            using var stop=ct.Register(()=>Stop(process));
            int n=await pipe.ReadAsync(b,ct).ConfigureAwait(false);
            if(n==0){await process.WaitForExitAsync(ct).ConfigureAwait(false);ct.ThrowIfCancellationRequested();if(process.ExitCode!=0)throw Explain(await diagnostic.WaitAsync(ct).ConfigureAwait(false));}
            return n;
        }
        protected override void Dispose(bool disposing){
            if(disposing&&!disposed){disposed=true;Stop(process);pipe.Dispose();process.Dispose();}
            base.Dispose(disposing);
        }
        public override void Flush()=>throw new NotSupportedException();
        public override long Seek(long offset,SeekOrigin origin)=>throw new NotSupportedException();
        public override void SetLength(long length)=>throw new NotSupportedException();
        public override void Write(byte[] b,int offset,int count)=>throw new NotSupportedException();
    }
}

internal sealed class MtsgHelperException(string message) : IOException(message) {}
