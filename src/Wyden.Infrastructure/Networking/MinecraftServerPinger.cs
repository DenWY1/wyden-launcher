using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wyden.Core.Interfaces;
using Wyden.Core.Models;

namespace Wyden.Infrastructure.Networking;

/// <summary>
/// Нативный клиент протокола Minecraft Server List Ping (SLP 1.7+ / 1.21+) с поддержкой DNS SRV (_minecraft._tcp).
/// Загружает реальный онлайн, пинг (мс), версию, MOTD и favicon сервера в Base64.
/// </summary>
public sealed partial class MinecraftServerPinger : IServerPinger
{
    private const int ProtocolVersion = 767; // 1.21.x

    public async Task<ServerPingResult> PingAsync(string address, int port = 25565, CancellationToken ct = default)
    {
        var host = address.Trim();
        if (string.IsNullOrWhiteSpace(host))
            return new ServerPingResult { IsOnline = false, ErrorMessage = "Пустой адрес сервера" };

        var connectHost = host;
        var connectPort = port is > 0 and <= 65535 ? port : 25565;

        // Попытка разрешить SRV-запись _minecraft._tcp.<host> для стандартного порта
        if (connectPort == 25565 && !System.Net.IPAddress.TryParse(host, out _))
        {
            var srv = await Task.Run(() => TryResolveMinecraftSrv(host), ct).ConfigureAwait(false);
            if (srv is not null)
            {
                connectHost = srv.Value.Target;
                connectPort = srv.Value.Port;
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(4.5));
        var token = timeoutCts.Token;

        try
        {
            using var tcp = new TcpClient { NoDelay = true };
            var connectSw = Stopwatch.StartNew();
            await tcp.ConnectAsync(connectHost, connectPort, token).ConfigureAwait(false);
            var tcpConnectMs = (int)connectSw.ElapsedMilliseconds;

            await using var stream = tcp.GetStream();

            // 1. Handshake Packet (ID 0x00)
            var handshakePayload = BuildHandshakePacket(host, (ushort)connectPort);
            await WritePacketAsync(stream, 0x00, handshakePayload, token).ConfigureAwait(false);

            // 2. Status Request Packet (ID 0x00, empty payload)
            await WritePacketAsync(stream, 0x00, [], token).ConfigureAwait(false);

            // 3. Read Status Response Packet (ID 0x00)
            var (packetId, responsePayload) = await ReadPacketAsync(stream, token).ConfigureAwait(false);
            if (packetId != 0x00)
                return new ServerPingResult { IsOnline = false, ErrorMessage = "Некорректный ответ SLP" };

            var json = ReadMcString(responsePayload);
            var result = ParseStatusJson(json);

            // 4. Ping Packet (ID 0x01) -> Pong для точного пинга
            var latencyMs = tcpConnectMs;
            try
            {
                var pingSw = Stopwatch.StartNew();
                var payloadLong = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var pingBytes = BitConverter.GetBytes(payloadLong);
                if (BitConverter.IsLittleEndian) Array.Reverse(pingBytes);

                await WritePacketAsync(stream, 0x01, pingBytes, token).ConfigureAwait(false);
                var (pongId, _) = await ReadPacketAsync(stream, token).ConfigureAwait(false);
                pingSw.Stop();
                if (pongId == 0x01)
                    latencyMs = Math.Max(1, (int)pingSw.ElapsedMilliseconds);
            }
            catch
            {
                // Некоторые прокси закрывают сокет после Status Response — оставляем время TCP-подключения
            }

            result.LatencyMs = Math.Max(1, latencyMs);
            result.IsOnline = true;
            return result;
        }
        catch (OperationCanceledException)
        {
            return new ServerPingResult { IsOnline = false, ErrorMessage = "Таймаут подключения" };
        }
        catch (Exception ex)
        {
            return new ServerPingResult { IsOnline = false, ErrorMessage = ex.Message };
        }
    }

    private static byte[] BuildHandshakePacket(string host, ushort port)
    {
        using var ms = new MemoryStream();
        WriteVarInt(ms, ProtocolVersion);
        WriteMcString(ms, host);
        ms.WriteByte((byte)(port >> 8));
        ms.WriteByte((byte)(port & 0xFF));
        WriteVarInt(ms, 1); // Next state = Status
        return ms.ToArray();
    }

    private static async Task WritePacketAsync(NetworkStream stream, int packetId, byte[] payload, CancellationToken ct)
    {
        using var body = new MemoryStream();
        WriteVarInt(body, packetId);
        if (payload.Length > 0)
            body.Write(payload, 0, payload.Length);

        var bodyBytes = body.ToArray();
        using var frame = new MemoryStream();
        WriteVarInt(frame, bodyBytes.Length);
        frame.Write(bodyBytes, 0, bodyBytes.Length);

        var frameBytes = frame.ToArray();
        await stream.WriteAsync(frameBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<(int PacketId, byte[] Payload)> ReadPacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var packetLength = await ReadVarIntAsync(stream, ct).ConfigureAwait(false);
        if (packetLength is <= 0 or > 2 * 1024 * 1024)
            throw new InvalidDataException($"Недопустимый размер пакета SLP: {packetLength}");

        var buf = new byte[packetLength];
        await ReadExactAsync(stream, buf, ct).ConfigureAwait(false);

        var offset = 0;
        var packetId = ReadVarInt(buf, ref offset);
        var payload = buf[offset..];
        return (packetId, payload);
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Сервер закрыл соединение");
            total += read;
        }
    }

    private static void WriteVarInt(Stream stream, int value)
    {
        var u = unchecked((uint)value);
        while ((u & ~0x7Fu) != 0)
        {
            stream.WriteByte((byte)((u & 0x7Fu) | 0x80u));
            u >>= 7;
        }
        stream.WriteByte((byte)u);
    }

    private static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken ct)
    {
        var result = 0;
        var shift = 0;
        var one = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException();
            var b = one[0];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift >= 35) throw new InvalidDataException("VarInt слишком длинный");
        }
    }

    private static int ReadVarInt(byte[] buf, ref int offset)
    {
        var result = 0;
        var shift = 0;
        while (true)
        {
            if (offset >= buf.Length) throw new EndOfStreamException();
            var b = buf[offset++];
            result |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
            shift += 7;
            if (shift >= 35) throw new InvalidDataException("VarInt слишком длинный");
        }
    }

    private static void WriteMcString(Stream stream, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static string ReadMcString(byte[] payload)
    {
        var offset = 0;
        var len = ReadVarInt(payload, ref offset);
        if (len < 0 || offset + len > payload.Length)
            throw new InvalidDataException("Некорректная длина JSON-строки SLP");
        return Encoding.UTF8.GetString(payload, offset, len);
    }

    private static ServerPingResult ParseStatusJson(string json)
    {
        var result = new ServerPingResult();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("version", out var verEl) &&
            verEl.TryGetProperty("name", out var verName) &&
            verName.ValueKind == JsonValueKind.String)
        {
            result.VersionName = StripFormatting(verName.GetString() ?? string.Empty).Trim();
        }

        if (root.TryGetProperty("players", out var playersEl))
        {
            if (playersEl.TryGetProperty("online", out var onEl) && onEl.TryGetInt32(out var onVal))
                result.OnlinePlayers = onVal;
            if (playersEl.TryGetProperty("max", out var maxEl) && maxEl.TryGetInt32(out var maxVal))
                result.MaxPlayers = maxVal;
        }

        if (root.TryGetProperty("description", out var descEl))
        {
            var sb = new StringBuilder();
            ExtractText(descEl, sb);
            result.MotdPlain = StripFormatting(sb.ToString()).Replace("\r", "").Replace("\n", " ").Trim();
        }

        if (root.TryGetProperty("favicon", out var favEl) && favEl.ValueKind == JsonValueKind.String)
        {
            var raw = favEl.GetString();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                const string prefix = "data:image/png;base64,";
                var idx = raw.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
                result.FaviconBase64 = idx >= 0
                    ? raw[(idx + 7)..].Trim()
                    : raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? raw[prefix.Length..].Trim()
                        : raw.Trim();
            }
        }

        return result;
    }

    private static void ExtractText(JsonElement el, StringBuilder sb)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                sb.Append(el.GetString());
                break;
            case JsonValueKind.Object:
                if (el.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
                if (el.TryGetProperty("extra", out var extra) && extra.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in extra.EnumerateArray())
                        ExtractText(item, sb);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in el.EnumerateArray())
                    ExtractText(item, sb);
                break;
        }
    }

    private static string StripFormatting(string input) =>
        McColorRegex().Replace(input, string.Empty);

    [GeneratedRegex("§.", RegexOptions.Compiled)]
    private static partial Regex McColorRegex();

    // --- Нативный Windows DNS SRV-резолвер (_minecraft._tcp.<host>) через dnsapi.dll ---

    private const ushort DnsTypeSrv = 33;

    [StructLayout(LayoutKind.Sequential)]
    private struct DnsSrvRecord
    {
        public IntPtr pNext;
        public IntPtr pName;
        public ushort wType;
        public ushort wDataLength;
        public uint flags;
        public uint dwTtl;
        public uint dwReserved;
        public IntPtr pNameTarget;
        public ushort wPriority;
        public ushort wWeight;
        public ushort wPort;
        public ushort Pad;
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsQuery_W", CharSet = CharSet.Unicode)]
    private static extern int DnsQuery(
        string pszName,
        ushort wType,
        int options,
        IntPtr pExtra,
        out IntPtr ppQueryResults,
        IntPtr pReserved);

    [DllImport("dnsapi.dll", CharSet = CharSet.Auto)]
    private static extern void DnsRecordListFree(IntPtr pRecordList, int freeType);

    private static (string Target, int Port)? TryResolveMinecraftSrv(string host)
    {
        IntPtr ptr = IntPtr.Zero;
        try
        {
            var status = DnsQuery($"_minecraft._tcp.{host}", DnsTypeSrv, 0, IntPtr.Zero, out ptr, IntPtr.Zero);
            if (status != 0 || ptr == IntPtr.Zero)
                return null;

            var curr = ptr;
            while (curr != IntPtr.Zero)
            {
                var rec = Marshal.PtrToStructure<DnsSrvRecord>(curr);
                if (rec.wType == DnsTypeSrv && rec.pNameTarget != IntPtr.Zero)
                {
                    var target = Marshal.PtrToStringUni(rec.pNameTarget)?.TrimEnd('.');
                    if (!string.IsNullOrWhiteSpace(target) && rec.wPort > 0)
                        return (target, rec.wPort);
                }
                curr = rec.pNext;
            }
        }
        catch
        {
            // Игнорируем сбой SRV — откатываемся на прямой TCP host:25565
        }
        finally
        {
            if (ptr != IntPtr.Zero)
                DnsRecordListFree(ptr, 1);
        }

        return null;
    }
}
