using System.Net;
using System.Net.Http;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MsSftp;

internal sealed class MtsgPairing
{
    internal Uri Origin { get; }
    readonly byte[] pin;
    readonly string ticket;
    readonly string claim=Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    static Uri ParseOrigin(string url)
    {
        if(!url.StartsWith("https://",StringComparison.OrdinalIgnoreCase) ||
           url.Any(c=>char.IsControl(c)||char.IsWhiteSpace(c)||"@?#%\\".Contains(c)) ||
           url[8..].TrimEnd('/').Contains('/') || url.EndsWith("//") || url.TrimEnd('/').EndsWith(':') ||
           !Uri.TryCreate(url,UriKind.Absolute,out var u) || u.Port<1 ||
           u.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            throw new FormatException();
        return u;
    }

    internal MtsgPairing(string code)
    {
        code=code.Trim();
        if(!code.StartsWith("MTSG1-",StringComparison.Ordinal)||code.Length>4096||
           code[6..].Any(c=>!char.IsAsciiLetterOrDigit(c)&&c!='-'&&c!='_'))throw new FormatException();
        string b64=code[6..].Replace('-','+').Replace('_','/');
        var raw=Convert.FromBase64String(b64.PadRight((b64.Length+3)/4*4,'='));
        if(raw.Length is <=56 or >2104)throw new FormatException();
        pin=raw[..32];
        ticket=Convert.ToHexString(raw[32..56]).ToLowerInvariant();
        Origin=ParseOrigin(new UTF8Encoding(false,true).GetString(raw,56,raw.Length-56));
    }

    internal LoginProfile Approved(JsonElement result)
    {
        if(result.GetProperty("state").GetString()!="approved")throw new FormatException();
        var ep=result.GetProperty("endpoint");
        if(ParseOrigin(ep.GetProperty("url").GetString()??"")!=Origin ||
           !CryptographicOperations.FixedTimeEquals(pin,MtsgRemote.Hex32(ep.GetProperty("fingerprint").GetString()??"")))
            throw new FormatException();
        string token=ep.GetProperty("dataToken").GetString()??"";
        _=MtsgRemote.Hex32(token);
        return new LoginProfile("mtsg",Origin.IdnHost,Origin.Port,Convert.ToHexString(pin),token,"");
    }

    internal HttpMessageHandler Transport()
    {
        if(!OperatingSystem.IsWindowsVersionAtLeast(10,0,20348))return new MtsgQuicBridge(pin);
        return new SocketsHttpHandler {
            AllowAutoRedirect=false,UseProxy=false,UseCookies=false,MaxResponseHeadersLength=16,
            SslOptions=new() { EnabledSslProtocols=SslProtocols.Tls13,
                RemoteCertificateValidationCallback=(_,cert,_,_)=>MtsgRemote.PinMatches(cert,pin,DateTime.UtcNow) }
        };
    }

    internal async Task<LoginProfile> Exchange(HttpClient http,CancellationToken ct)
    {
        for(bool first=true;;first=false){
            if(!first)await Task.Delay(2000,ct);
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            var payload=JsonSerializer.SerializeToUtf8Bytes(new {ticket,claim,label=first?"MS-SFTP":""});
            using var req=new HttpRequestMessage(HttpMethod.Post,new Uri(Origin,first?"/v1/pair/request":"/v1/pair/result")){
                Content=new ByteArrayContent(payload)
            };
            req.Content.Headers.ContentType=new("application/json");
            using var res=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
            if(res.StatusCode!=HttpStatusCode.OK)throw new IOException();
            using var input=await res.Content.ReadAsStreamAsync(timeout.Token);
            byte[] buffer=new byte[16385];
            int count=await input.ReadAtLeastAsync(buffer.AsMemory(),buffer.Length,false,timeout.Token);
            if(count==buffer.Length)throw new IOException();
            using var doc=JsonDocument.Parse(buffer.AsMemory(0,count));
            ct.ThrowIfCancellationRequested();
            string? state=doc.RootElement.GetProperty("state").GetString();
            if(state=="pending")continue;
            if(state=="denied")throw new UnauthorizedAccessException();
            if(first)throw new FormatException();
            return Approved(doc.RootElement);
        }
    }
}
