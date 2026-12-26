using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace CubeNova;

/// <summary>Minecraft Server List Ping：查詢伺服器的人數、版本、MOTD 與延遲</summary>
public static class ServerPing
{
    static readonly Dictionary<string, (string host, int port)?> SrvCache = new();

    /// <summary>把 "host"、"host:port"、"[ipv6]:port" 拆開；explicitPort 表示使用者有寫連接埠</summary>
    public static (string host, int port, bool explicitPort) Parse(string address)
    {
        address = address.Trim();
        string host = address;
        int port = 25565;
        bool ex = false;
        if (address.StartsWith("["))
        {
            int end = address.IndexOf(']');
            if (end > 0)
            {
                host = address[1..end];
                if (address.Length > end + 2 && address[end + 1] == ':' && int.TryParse(address[(end + 2)..], out var p6))
                {
                    port = p6;
                    ex = true;
                }
            }
        }
        else
        {
            int c = address.LastIndexOf(':');
            if (c > 0 && address.IndexOf(':') == c && int.TryParse(address[(c + 1)..], out var p))
            {
                host = address[..c];
                port = p;
                ex = true;
            }
        }
        return (host, port, ex);
    }

    /// <summary>很多伺服器 (例如 Aternos) 用 SRV 記錄指定真正的連接埠；.NET 沒有內建 SRV 查詢，所以用 PowerShell 查一次並快取</summary>
    static async Task<(string host, int port)?> LookupSrv(string host)
    {
        if (!Regex.IsMatch(host, @"^[A-Za-z0-9.-]+$") || !host.Contains('.') || Regex.IsMatch(host, @"^\d+\.\d+\.\d+\.\d+$"))
            return null;
        lock (SrvCache) { if (SrvCache.TryGetValue(host, out var c)) return c; }
        (string, int)? found = null;
        try
        {
            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "$r = Resolve-DnsName -Type SRV -Name '_minecraft._tcp." + host + "' -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.Type -eq 'SRV' } | Select-Object -First 1; " +
                "if ($r) { Write-Output ($r.NameTarget.TrimEnd('.') + ' ' + $r.Port) }");
            using var p = Process.Start(psi);
            if (p != null)
            {
                var read = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(4000)) { try { p.Kill(true); } catch { } }
                else
                {
                    string[] parts = (await read).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && int.TryParse(parts[1], out var sp)) found = (parts[0], sp);
                }
            }
        }
        catch { }
        lock (SrvCache) SrvCache[host] = found;
        return found;
    }

    static void WriteVarInt(List<byte> o, int v)
    {
        uint u = (uint)v;
        while ((u & ~0x7Fu) != 0) { o.Add((byte)((u & 0x7F) | 0x80)); u >>= 7; }
        o.Add((byte)u);
    }

    static void WriteString(List<byte> o, string s)
    {
        var b = Encoding.UTF8.GetBytes(s);
        WriteVarInt(o, b.Length);
        o.AddRange(b);
    }

    static byte[] Packet(List<byte> body)
    {
        var o = new List<byte>();
        WriteVarInt(o, body.Count);
        o.AddRange(body);
        return o.ToArray();
    }

    static async Task<int> ReadVarInt(Stream s, CancellationToken ct)
    {
        int val = 0, shift = 0;
        var b = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(b.AsMemory(0, 1), ct) == 0) throw new EndOfStreamException();
            val |= (b[0] & 0x7F) << shift;
            if ((b[0] & 0x80) == 0) return val;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("bad varint");
        }
    }

    static int ReadVarInt(byte[] buf, ref int i)
    {
        int val = 0, shift = 0;
        while (true)
        {
            if (i >= buf.Length) throw new EndOfStreamException();
            byte b = buf[i++];
            val |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return val;
            shift += 7;
            if (shift > 35) throw new InvalidDataException("bad varint");
        }
    }

    static async Task<byte[]> ReadPacket(Stream s, CancellationToken ct)
    {
        int len = await ReadVarInt(s, ct);
        if (len <= 0 || len > 4 * 1024 * 1024) throw new InvalidDataException("bad packet length");
        var buf = new byte[len];
        await s.ReadExactlyAsync(buf.AsMemory(0, len), ct);
        return buf;
    }

    static string Flatten(JToken? d)
    {
        if (d == null) return "";
        if (d.Type == JTokenType.String) return (string?)d ?? "";
        var sb = new StringBuilder();
        if (d is JObject o)
        {
            sb.Append((string?)o["text"] ?? "");
            if (o["extra"] is JArray ex) foreach (var e in ex) sb.Append(Flatten(e));
        }
        else if (d is JArray arr)
        {
            foreach (var e in arr) sb.Append(Flatten(e));
        }
        return sb.ToString();
    }

    public static async Task<object> Query(string address)
    {
        var (host, port, ex) = Parse(address);
        if (host == "") return Fail("empty address");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(7));
        var ct = cts.Token;
        try
        {
            string connectHost = host;
            int connectPort = port;
            if (!ex)
            {
                var srv = await LookupSrv(host);
                if (srv != null) { connectHost = srv.Value.host; connectPort = srv.Value.port; }
            }

            using var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(connectHost, connectPort, ct);
            using var stream = tcp.GetStream();

            // 握手 → 狀態請求
            var hs = new List<byte>();
            WriteVarInt(hs, 0);
            WriteVarInt(hs, 767);
            WriteString(hs, host);
            hs.Add((byte)(port >> 8));
            hs.Add((byte)(port & 0xFF));
            WriteVarInt(hs, 1);
            await stream.WriteAsync(Packet(hs), ct);
            await stream.WriteAsync(new byte[] { 1, 0 }, ct);
            await stream.FlushAsync(ct);

            var resp = await ReadPacket(stream, ct);
            int i = 0;
            int id = ReadVarInt(resp, ref i);
            if (id != 0) throw new InvalidDataException("unexpected packet");
            int slen = ReadVarInt(resp, ref i);
            string json = Encoding.UTF8.GetString(resp, i, Math.Min(slen, resp.Length - i));
            var j = JObject.Parse(json);

            // 延遲：用 ping 封包量一次來回
            int latency = -1;
            try
            {
                var pb = new List<byte>();
                WriteVarInt(pb, 1);
                long stamp = Environment.TickCount64;
                for (int k = 7; k >= 0; k--) pb.Add((byte)(stamp >> (k * 8)));
                var sw = Stopwatch.StartNew();
                await stream.WriteAsync(Packet(pb), ct);
                await stream.FlushAsync(ct);
                await ReadPacket(stream, ct);
                sw.Stop();
                latency = (int)Math.Max(1, sw.ElapsedMilliseconds);
            }
            catch { }

            string motd = Regex.Replace(Flatten(j["description"]), "§.", "").Trim();
            if (motd.Length > 200) motd = motd[..200];
            string fav = (string?)j["favicon"] ?? "";
            if (!fav.StartsWith("data:image/png;base64,")) fav = "";
            return new
            {
                online = true,
                players = (int?)j["players"]?["online"] ?? 0,
                maxPlayers = (int?)j["players"]?["max"] ?? 0,
                version = Regex.Replace((string?)j["version"]?["name"] ?? "", "§.", ""),
                motd,
                latency,
                favicon = fav,
                error = "",
            };
        }
        catch (OperationCanceledException) { return Fail("timeout"); }
        catch (Exception e) { return Fail(e.Message); }
    }

    static object Fail(string err) => new
    {
        online = false, players = 0, maxPlayers = 0, version = "", motd = "", latency = -1, favicon = "", error = err,
    };
}
