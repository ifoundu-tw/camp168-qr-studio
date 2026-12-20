using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

internal static class LstLoopbackBroker
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    internal static void PreventInheritance(IntPtr handle)
    {
        if (!SetHandleInformation(handle, 1, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    internal const int Port = 17843;
    private const int HeaderLimit = 4096;
    private const int CommandBodyLimit = 512;
    private const int VaultBodyLimit = 5632;
    internal const int RequestTimeoutMs = 2800;
    private static readonly Regex Field = new Regex("\\A[\\t\\r\\n ]*\"([a-z]+)\"[\\t\\r\\n ]*:[\\t\\r\\n ]*\"([a-z0-9-]*)\"[\\t\\r\\n ]*\\z");
    internal static readonly Regex Nonce = new Regex("\\A[0-9a-f]{32}\\z");
    private static readonly Regex Proof = new Regex("\\A[0-9a-f]{64}\\z");
    private static readonly Regex Layout = new Regex(
        @"\Alayout--([0-9]{1,6})--([0-9]{1,6})--([0-9]{1,6})--([0-9]{1,6})--([0-9]{1,6})--" +
        @"(login|renewal|api|diagnostics|none)--([0-9]{1,6})--([0-9]{1,6})--([0-9]{1,6})--([0-9]{1,6})\z");

    internal static string LayoutJson(string code)
    {
        if (String.IsNullOrEmpty(code)) return null;
        Match match = Layout.Match(code);
        if (!match.Success) return null;
        int width = Int32.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        int height = Int32.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        int scrollWidth = Int32.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        int scrollHeight = Int32.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
        int dpr = Int32.Parse(match.Groups[5].Value, CultureInfo.InvariantCulture);
        int mask = Int32.Parse(match.Groups[7].Value, CultureInfo.InvariantCulture);
        int count = Int32.Parse(match.Groups[8].Value, CultureInfo.InvariantCulture);
        int maxX = Int32.Parse(match.Groups[9].Value, CultureInfo.InvariantCulture);
        int maxY = Int32.Parse(match.Groups[10].Value, CultureInfo.InvariantCulture);
        int documentMask = (scrollWidth > width ? 1 : 0) | (scrollHeight > height ? 2 : 0);
        if (dpr < 1 || dpr > 9999 || mask > 1023 || count > 10000 || (mask & 3) != documentMask) return null;
        return "{\"code\":\"layout\",\"viewport\":{\"width\":" + width + ",\"height\":" + height +
            ",\"devicePixelRatio\":" + (dpr / 100.0).ToString(CultureInfo.InvariantCulture) +
            "},\"document\":{\"scrollWidth\":" + scrollWidth + ",\"scrollHeight\":" + scrollHeight +
            "},\"panel\":\"" + match.Groups[6].Value + "\",\"overflow\":{\"horizontal\":" +
            (scrollWidth > width ? "true" : "false") + ",\"vertical\":" +
            (scrollHeight > height ? "true" : "false") + ",\"mask\":" + mask + ",\"count\":" + count +
            ",\"maxX\":" + maxX + ",\"maxY\":" + maxY + "}}";
    }
    internal static readonly HashSet<string> Codes = new HashSet<string>(StringComparer.Ordinal)
    {
        "ready", "sign-in-required", "not-enabled", "expired", "busy", "cooldown",
        "wait-next-code", "renewed", "failed", "unknown", "unavailable"
    };
    internal static readonly HashSet<string> LoginCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        "logged-in", "already-logged-in", "login-not-configured", "login-rejected",
        "otp-unavailable", "interactive-required", "unavailable", "unknown", "busy"
    };

    internal sealed class Ticket
    {
        internal readonly string Nonce;
        internal readonly string Id;
        internal readonly long Expires;
        internal readonly string Body;

        internal Ticket(byte[] key, string nonce, string action, string managementPayload = null)
        {
            byte[] id = new byte[16];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(id);
            Nonce = nonce;
            Id = Hex(id);
            Expires = Now() + ((action == "ensure-access" || action == "renew-once" || action == "scheduled-access") ? 90000 : 20000);
            string expires = Expires.ToString(CultureInfo.InvariantCulture);
            string data = managementPayload == null ? null : SealManagement(key, managementPayload);
            string signature = Sign(key, (data == null ? "v1" : "v7") + "|command|" + Nonce + "|" + Id + "|" + action + "|" + expires +
                (data == null ? "" : "|" + data));
            Body = "{\"id\":\"" + Id + "\",\"action\":\"" + action + "\",\"expires\":" + expires +
                (data == null ? "" : ",\"data\":\"" + data + "\"") + ",\"proof\":\"" + signature + "\"}";
        }
    }

    // Encrypt management arguments separately from the existing AES-GCM vault.
    // The complete IV+ciphertext is authenticated by the command HMAC before JS decrypts.
    private static string SealManagement(byte[] key, string value)
    {
        byte[] plain = Encoding.UTF8.GetBytes(value), derived = null, iv = new byte[16], encrypted = null;
        try
        {
            using (var hmac = new HMACSHA256(key)) derived = hmac.ComputeHash(Encoding.ASCII.GetBytes("v7|management|aes-cbc"));
            using (RandomNumberGenerator random = RandomNumberGenerator.Create()) random.GetBytes(iv);
            using (Aes aes = Aes.Create())
            {
                aes.Key = derived; aes.IV = iv; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                using (ICryptoTransform transform = aes.CreateEncryptor()) encrypted = transform.TransformFinalBlock(plain, 0, plain.Length);
            }
            return Hex(iv) + Hex(encrypted);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
            if (derived != null) Array.Clear(derived, 0, derived.Length);
            if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length);
        }
    }

    internal sealed class Request
    {
        internal string Method;
        internal string Path;
        internal string Origin;
        internal string PreflightMethod;
        internal string Body;
    }

    internal static Request ReadRequest(NetworkStream stream, int port, int timeout)
    {
        byte[] bytes = new byte[HeaderLimit + VaultBodyLimit];
        Stopwatch elapsed = Stopwatch.StartNew();
        int end = -1;
        int length = 0;
        while (end < 0 && length < HeaderLimit)
        {
            int count = Read(stream, bytes, length, HeaderLimit - length, timeout, elapsed);
            if (count <= 0) return null;
            int previous = length;
            length += count;
            for (int i = Math.Max(0, previous - 3); i + 3 < length; i++)
            {
                if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
                {
                    end = i + 4;
                    break;
                }
            }
        }
        if (end < 0) return null;

        string[] lines = Encoding.ASCII.GetString(bytes, 0, end - 4).Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length < 2 || lines.Length > 64) return null;
        string[] start = lines[0].Split(' ');
        if (start.Length != 3 || start[2] != "HTTP/1.1") return null;

        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int split = lines[i].IndexOf(':');
            if (split <= 0) return null;
            string name = lines[i].Substring(0, split);
            if (!Regex.IsMatch(name, "\\A[A-Za-z0-9-]+\\z") || headers.ContainsKey(name)) return null;
            headers.Add(name, lines[i].Substring(split + 1).Trim(' ', '\t'));
        }
        if (Get(headers, "Host") != "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture) || headers.ContainsKey("Transfer-Encoding")) return null;
        string origin = Get(headers, "Origin");
        if (origin != "http://tauri.localhost" && origin != "https://tauri.localhost") return null;

        int bodyLength = 0;
        if (start[0] == "POST")
        {
            if (Get(headers, "Content-Type") != "application/json" ||
                !Int32.TryParse(Get(headers, "Content-Length"), NumberStyles.None, CultureInfo.InvariantCulture, out bodyLength) ||
                bodyLength < 1 || bodyLength > (start[1] == "/v2/vault" ? VaultBodyLimit : start[1] == "/v6/schedule" || start[1] == "/v7/result" ? 4096 : CommandBodyLimit)) return null;
        }
        if (length > end + bodyLength) return null;
        while (length < end + bodyLength)
        {
            int count = Read(stream, bytes, length, end + bodyLength - length, timeout, elapsed);
            if (count <= 0) return null;
            length += count;
        }
        return new Request
        {
            Method = start[0], Path = start[1], Origin = origin,
            PreflightMethod = Get(headers, "Access-Control-Request-Method"),
            Body = Encoding.ASCII.GetString(bytes, end, bodyLength)
        };
    }

    private static int Read(NetworkStream stream, byte[] bytes, int offset, int length, int timeout, Stopwatch elapsed)
    {
        int remaining = timeout - (int)elapsed.ElapsedMilliseconds;
        if (remaining <= 0) return 0;
        stream.ReadTimeout = remaining;
        return stream.Read(bytes, offset, length);
    }

    internal static Dictionary<string, string> ParseFields(string body, int count)
    {
        body = body.Trim();
        if (body.Length < 2 || body[0] != '{' || body[body.Length - 1] != '}') return null;
        string[] fields = body.Substring(1, body.Length - 2).Split(',');
        if (fields.Length != count) return null;
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string field in fields)
        {
            Match match = Field.Match(field);
            if (!match.Success || result.ContainsKey(match.Groups[1].Value)) return null;
            result.Add(match.Groups[1].Value, match.Groups[2].Value);
        }
        return result;
    }

    internal static string Get(Dictionary<string, string> values, string name)
    {
        string value;
        return values.TryGetValue(name, out value) ? value : "";
    }

    internal static void Reply(NetworkStream stream, int status, string origin, string body, bool preflight = false)
    {
        string reason = status == 200 ? "OK" : status == 204 ? "No Content" : status == 400 ? "Bad Request" :
            status == 403 ? "Forbidden" : status == 404 ? "Not Found" : "Method Not Allowed";
        byte[] payload = Encoding.ASCII.GetBytes(body ?? "");
        StringBuilder response = new StringBuilder();
        response.Append("HTTP/1.1 ").Append(status).Append(' ').Append(reason).Append("\r\n");
        response.Append("Cache-Control: no-store\r\nConnection: close\r\nX-Content-Type-Options: nosniff\r\n");
        if (origin != null)
        {
            response.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\nVary: Origin\r\n");
            if (preflight) response.Append("Access-Control-Allow-Methods: POST\r\nAccess-Control-Allow-Headers: content-type\r\nAccess-Control-Max-Age: 60\r\n");
        }
        if (body != null) response.Append("Content-Type: application/json\r\n");
        if (status != 204) response.Append("Content-Length: ").Append(payload.Length).Append("\r\n");
        response.Append("\r\n");
        byte[] header = Encoding.ASCII.GetBytes(response.ToString());
        stream.WriteTimeout = 1000;
        stream.Write(header, 0, header.Length);
        if (payload.Length > 0) stream.Write(payload, 0, payload.Length);
    }

    internal static string Sign(byte[] key, string message)
    {
        using (HMACSHA256 signer = new HMACSHA256(key))
            return Hex(signer.ComputeHash(Encoding.ASCII.GetBytes(message)));
    }

    internal static bool Verify(byte[] key, string message, string proof)
    {
        if (!Proof.IsMatch(proof)) return false;
        string expected = Sign(key, message);
        int difference = 0;
        for (int i = 0; i < expected.Length; i++) difference |= expected[i] ^ proof[i];
        return difference == 0;
    }

    private static string Hex(byte[] bytes)
    {
        return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    internal static long Now()
    {
        return (DateTime.UtcNow.Ticks - 621355968000000000L) / TimeSpan.TicksPerMillisecond;
    }
}
