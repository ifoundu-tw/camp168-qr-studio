using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

internal static class LstTotpVault
{
    private const string Prefix = "LeiShenTower.LocalRenewal.Totp.v1/";
    private const uint Generic = 1;
    private const uint LocalMachine = 2;
    private const int NotFound = 1168;
    private const byte Version = 1;
    private const int IvSize = 12;
    private const int HeaderSize = 1 + IvSize;
    private const int MinimumDataSize = 17;
    private const int MaximumDataSize = 2470;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        internal uint Flags;
        internal uint Type;
        [MarshalAs(UnmanagedType.LPWStr)] internal string TargetName;
        [MarshalAs(UnmanagedType.LPWStr)] internal string Comment;
        internal System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        internal uint CredentialBlobSize;
        internal IntPtr CredentialBlob;
        internal uint Persist;
        internal uint AttributeCount;
        internal IntPtr Attributes;
        [MarshalAs(UnmanagedType.LPWStr)] internal string TargetAlias;
        [MarshalAs(UnmanagedType.LPWStr)] internal string UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteCredential(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadCredential(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteCredential(string target, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void FreeCredential(IntPtr credential);

    internal static void Save(string binding, string iv, string data)
    {
        string target = Target(binding);
        byte[] envelope = BuildEnvelope(iv, data);
        IntPtr buffer = IntPtr.Zero;
        try
        {
            buffer = Marshal.AllocHGlobal(envelope.Length);
            Marshal.Copy(envelope, 0, buffer, envelope.Length);
            Credential credential = new Credential
            {
                Type = Generic,
                TargetName = target,
                CredentialBlobSize = (uint)envelope.Length,
                CredentialBlob = buffer,
                Persist = LocalMachine
            };
            if (!WriteCredential(ref credential, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                for (int i = 0; i < envelope.Length; i++) Marshal.WriteByte(buffer, i, 0);
                Marshal.FreeHGlobal(buffer);
            }
            Array.Clear(envelope, 0, envelope.Length);
        }
    }

    internal static string[] Load(string binding)
    {
        string target = Target(binding);
        IntPtr buffer;
        if (!ReadCredential(target, Generic, 0, out buffer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound) return null;
            throw new Win32Exception(error);
        }

        try
        {
            if (buffer == IntPtr.Zero) throw new InvalidDataException("Invalid TOTP vault envelope.");
            Credential credential = (Credential)Marshal.PtrToStructure(buffer, typeof(Credential));
            if (credential.Type != Generic || credential.Persist != LocalMachine ||
                !String.Equals(credential.TargetName, target, StringComparison.Ordinal) ||
                credential.CredentialBlob == IntPtr.Zero ||
                credential.CredentialBlobSize < HeaderSize + MinimumDataSize ||
                credential.CredentialBlobSize > HeaderSize + MaximumDataSize)
                throw new InvalidDataException("Invalid TOTP vault envelope.");

            byte[] envelope = new byte[(int)credential.CredentialBlobSize];
            try
            {
                Marshal.Copy(credential.CredentialBlob, envelope, 0, envelope.Length);
                return ReadEnvelope(envelope);
            }
            finally { Array.Clear(envelope, 0, envelope.Length); }
        }
        finally
        {
            if (buffer != IntPtr.Zero) FreeCredential(buffer);
        }
    }

    internal static void Remove(string binding)
    {
        if (!DeleteCredential(Target(binding), Generic, 0))
        {
            int error = Marshal.GetLastWin32Error();
            if (error != NotFound) throw new Win32Exception(error);
        }
    }

    private static string Target(string binding)
    {
        if (!IsLowerHex(binding, 64, 64)) throw new ArgumentException("Invalid vault binding.", "binding");
        return Prefix + binding;
    }

    private static byte[] BuildEnvelope(string iv, string data)
    {
        if (!IsLowerHex(iv, IvSize * 2, IvSize * 2)) throw new ArgumentException("Invalid vault IV.", "iv");
        if (!IsLowerHex(data, MinimumDataSize * 2, MaximumDataSize * 2))
            throw new ArgumentException("Invalid vault ciphertext.", "data");

        byte[] envelope = new byte[HeaderSize + data.Length / 2];
        envelope[0] = Version;
        CopyHex(iv, envelope, 1);
        CopyHex(data, envelope, HeaderSize);
        return envelope;
    }

    private static string[] ReadEnvelope(byte[] envelope)
    {
        if (envelope.Length < HeaderSize + MinimumDataSize ||
            envelope.Length > HeaderSize + MaximumDataSize || envelope[0] != Version)
            throw new InvalidDataException("Invalid TOTP vault envelope.");

        return new[]
        {
            BitConverter.ToString(envelope, 1, IvSize).Replace("-", "").ToLowerInvariant(),
            BitConverter.ToString(envelope, HeaderSize, envelope.Length - HeaderSize).Replace("-", "").ToLowerInvariant()
        };
    }

    private static bool IsLowerHex(string value, int minimum, int maximum)
    {
        if (value == null || value.Length < minimum || value.Length > maximum || value.Length % 2 != 0)
            return false;

        foreach (char c in value)
            if ((c < '0' || c > '9') && (c < 'a' || c > 'f')) return false;

        return true;
    }

    private static void CopyHex(string value, byte[] destination, int offset)
    {
        for (int i = 0; i < value.Length; i += 2)
        {
            int high = value[i] <= '9' ? value[i] - '0' : value[i] - 'a' + 10;
            int low = value[i + 1] <= '9' ? value[i + 1] - '0' : value[i + 1] - 'a' + 10;
            destination[offset + i / 2] = (byte)((high << 4) | low);
        }
    }
}
