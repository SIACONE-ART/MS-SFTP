using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MsSftp;

internal static partial class Program
{
    static async Task TestMtsgLive(string mode)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(mode == "v2" ? 150 : 20));
        var pairing = new MtsgPairing(Console.ReadLine() ?? "");
        using var pairingHttp = new HttpClient(pairing.Transport());
        LoginProfile profile;
        try { profile = await pairing.Exchange(pairingHttp, stop.Token); }
        catch (UnauthorizedAccessException) when (mode == "deny")
        {
            Console.WriteLine("PASS denied by MTSG");
            return;
        }
        Check(mode is "approve" or "v2", "Unexpected approval");
        using var remote = new MtsgRemote(profile);
        var entry = remote.List("/").Entries.Single();
        Check(entry.Name == "interop.txt", "Fixture missing from QUIC listing");
        var data = remote.Preview("/interop.txt", 6, 64, stop.Token);
        Check(Encoding.ASCII.GetString(data) == "hello!", "QUIC payload mismatch");
        Console.WriteLine("PASS pairing, listing and QUIC read (" + remote.Backend + ")");

        using var helper = new HttpClient(new MtsgQuicBridge(MtsgRemote.Hex32(profile.User)));
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(pairing.Origin, "/v1/probe"))
        {
            Version = HttpVersion.Version30,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact
        };
        request.Headers.Authorization = new("Bearer", profile.Password);
        using var response = await helper.SendAsync(request, stop.Token);
        Check(response.StatusCode == HttpStatusCode.NoContent, "Go QUIC helper probe failed");
        Console.WriteLine("PASS Go QUIC helper");
        using (var wrongPin = new HttpClient(new MtsgQuicBridge(new byte[32])))
        using (var bad = new HttpRequestMessage(HttpMethod.Get, new Uri(pairing.Origin, "/v1/probe")))
        {
            bad.Headers.Authorization = new("Bearer", profile.Password);
            try
            {
                using var ignored = await wrongPin.SendAsync(bad, stop.Token);
                throw new Exception("Wrong certificate pin accepted");
            }
            catch (MtsgHelperException ex)
            {
                Check(ex.Message.Contains("[TLS_PIN_MISMATCH]", StringComparison.Ordinal), ex.Message);
                Check(!ex.Message.Contains(profile.Password, StringComparison.Ordinal) &&
                      !ex.Message.Contains(pairing.Origin.Authority, StringComparison.Ordinal), "Diagnostic leaked credentials or endpoint");
            }
        }
        Console.WriteLine("PASS safe TLS pin diagnostic");

        async Task<string> ReadRange(long first, long last)
        {
            using var segment = new HttpRequestMessage(HttpMethod.Get, new Uri(pairing.Origin, "/v1/files/interop.txt"))
            {
                Version = HttpVersion.Version30,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact
            };
            segment.Headers.Authorization = new("Bearer", profile.Password);
            segment.Headers.Range = new(first, last);
            using var part = await helper.SendAsync(segment, stop.Token);
            var range = part.Content.Headers.ContentRange;
            Check(part.StatusCode == HttpStatusCode.PartialContent &&
                range?.From == first && range.To == last && range.Length == 6, "Incorrect QUIC byte range");
            return Encoding.ASCII.GetString(await part.Content.ReadAsByteArrayAsync(stop.Token));
        }
        var parts = await Task.WhenAll(ReadRange(0,2), ReadRange(3,5));
        Check(string.Concat(parts) == "hello!", "Parallel chunks returned unexpected data");
        Console.WriteLine("PASS parallel HTTP/3 byte ranges");
        if (mode != "v2") return;
        var fixture = Path.Combine(Path.GetTempPath(), "mtsg-v2-" + Guid.NewGuid().ToString("N") + ".bin");
        using var helperRemote = new MtsgRemote(profile, forceHelper: true);
        try
        {
            foreach (var (name, size) in new (string, long)[] {
                ("empty-v2.bin", 0),
                ("large-v2.bin", (1L << 30) + 19),
                ("helper-v2.bin", (8L << 20) + 11)
            })
            {
                using (var file = File.Create(fixture))
                {
                    file.SetLength(size);
                    if(size>0){
                        file.Position = size - 3;
                        file.Write("end"u8);
                    }
                }
                string digest;
                using (var file = File.OpenRead(fixture))
                    digest = Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
                var state = new TransferState(4, true);
                var uploader = name == "helper-v2.bin" ? helperRemote : remote;
                uploader.Transfer(fixture, "/" + name, true, true, state, stop.Token);
                Check(state.Completed == size, "Upload byte count mismatch");
                Console.WriteLine("V2 " + name + " " + size + " " + digest);
            }
        }
        finally
        {
            if (File.Exists(fixture)) File.Delete(fixture);
        }


    }
}
