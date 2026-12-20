using System;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;

internal sealed class LstExternalClients
{
    private const byte FileVersion = 1;
    private const int FileHeaderBytes = 2;
    private const int MaximumFileBytes = 4096;
    private const int KeyBytes = 32;
    private const string KeyPrefix = "lst_";
    private const string HexDigits = "0123456789abcdef";
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("LeiShenTower.ExternalApiKey.v1");

    private readonly object gate = new object();
    private readonly string path;
    private bool readable;
    private bool enabled;
    private byte[] key;

    internal LstExternalClients(string path)
    {
        this.path = Path.GetFullPath(path);
        readable = TryLoad();
    }

    internal bool Enabled
    {
        get { lock (gate) return enabled; }
    }

    internal bool HasKey
    {
        get { lock (gate) return key != null; }
    }

    internal void SetEnabled(bool value)
    {
        lock (gate)
        {
            if (enabled == value) return;
            if (!readable) throw new InvalidOperationException("Generate a replacement external API key before enabling access.");
            Persist(value, key);
            enabled = value;
        }
    }

    internal string ReadKey()
    {
        lock (gate) return key == null ? null : FormatKey(key);
    }

    internal void Revoke()
    {
        lock (gate)
        {
            Persist(false, null);
            if (key != null) Array.Clear(key, 0, key.Length);
            key = null;
            enabled = false;
            readable = true;
        }
    }

    internal string RotateKey(bool enable = false)
    {
        lock (gate)
        {
            byte[] replacement = new byte[KeyBytes];
            bool active = enable || enabled;
            try
            {
                using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(replacement);
                string token = FormatKey(replacement);
                Persist(active, replacement);
                if (key != null) Array.Clear(key, 0, key.Length);
                key = replacement;
                enabled = active;
                readable = true;
                return token;
            }
            catch
            {
                Array.Clear(replacement, 0, replacement.Length);
                throw;
            }
        }
    }

    internal bool Authorize(string token)
    {
        if (!IsValidToken(token)) return false;

        lock (gate)
        {
            if (!enabled || key == null) return false;
            int difference = 0;
            for (int i = 0; i < key.Length; i++)
            {
                int offset = KeyPrefix.Length + i * 2;
                difference |= token[offset] ^ HexDigits[key[i] >> 4];
                difference |= token[offset + 1] ^ HexDigits[key[i] & 15];
            }
            return difference == 0;
        }
    }

    private bool TryLoad()
    {
        byte[] payload = null;
        try
        {
            byte[] encrypted;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new BinaryReader(stream))
                {
                    long length = stream.Length;
                    if (length < 1 || length > MaximumFileBytes) return false;
                    encrypted = reader.ReadBytes((int)length);
                    if (encrypted.Length != length) return false;
                }
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }

            payload = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            if (payload.Length != FileHeaderBytes && payload.Length != FileHeaderBytes + KeyBytes) return false;
            if (payload[0] != FileVersion || payload[1] > 1) return false;

            if (payload.Length == FileHeaderBytes + KeyBytes)
            {
                key = new byte[KeyBytes];
                Buffer.BlockCopy(payload, FileHeaderBytes, key, 0, KeyBytes);
            }
            enabled = payload[1] == 1;
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (SecurityException) { return false; }
        catch (CryptographicException) { return false; }
        finally { if (payload != null) Array.Clear(payload, 0, payload.Length); }
    }

    private void Persist(bool active, byte[] material)
    {
        byte[] payload = new byte[FileHeaderBytes + (material == null ? 0 : KeyBytes)];
        payload[0] = FileVersion;
        payload[1] = active ? (byte)1 : (byte)0;
        if (material != null) Buffer.BlockCopy(material, 0, payload, FileHeaderBytes, KeyBytes);

        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(payload, Entropy, DataProtectionScope.CurrentUser); }
        finally { Array.Clear(payload, 0, payload.Length); }

        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        bool removeTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                removeTemporary = true;
                stream.Write(encrypted, 0, encrypted.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
            removeTemporary = false;
        }
        finally
        {
            if (removeTemporary)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static bool IsValidToken(string token)
    {
        if (token == null || token.Length != KeyPrefix.Length + KeyBytes * 2 ||
            !token.StartsWith(KeyPrefix, StringComparison.Ordinal)) return false;
        for (int i = KeyPrefix.Length; i < token.Length; i++)
        {
            char digit = token[i];
            if ((digit < '0' || digit > '9') && (digit < 'a' || digit > 'f')) return false;
        }
        return true;
    }

    private static string FormatKey(byte[] material)
    {
        char[] token = new char[KeyPrefix.Length + KeyBytes * 2];
        try
        {
            KeyPrefix.CopyTo(0, token, 0, KeyPrefix.Length);
            for (int i = 0; i < material.Length; i++)
            {
                int offset = KeyPrefix.Length + i * 2;
                token[offset] = HexDigits[material[i] >> 4];
                token[offset + 1] = HexDigits[material[i] & 15];
            }
            return new string(token);
        }
        finally { Array.Clear(token, 0, token.Length); }
    }
}
