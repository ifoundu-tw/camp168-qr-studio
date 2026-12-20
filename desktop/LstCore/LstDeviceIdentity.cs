using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class LstDeviceIdentity
{
    private const string Target = "device_id.tw.com.shang-yu.lst-desktop";
    private const uint Generic = 1;
    private const uint Enterprise = 3;
    private const int NotFound = 1168;
    private const int DeviceLength = 32;
    private const int BlobLength = DeviceLength * 2;
    private static readonly object Sync = new object();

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

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadCredential(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteCredential(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", ExactSpelling = true)]
    private static extern void FreeCredential(IntPtr credential);

    internal static bool IsDevice(string value)
    {
        if (value == null || value.Length != DeviceLength) return false;
        foreach (char ch in value)
            if ((ch < '0' || ch > '9') && (ch < 'A' || ch > 'F')) return false;
        return true;
    }

    internal static string Resolve(string selected)
    {
        lock (Sync) return Resolve(selected, Load, Save);
    }

    internal static string Resolve(string selected, Func<string> load, Action<string> save)
    {
        if (selected == null || (selected.Length != 0 && !IsDevice(selected)))
            throw new ArgumentException("Invalid configured device ID.", "selected");
        if (load == null || save == null) throw new ArgumentNullException();

        string stored = NormalizeStored(load());
        if (selected.Length == 0 || selected == stored) return stored;

        save(selected);
        string confirmed = NormalizeStored(load());
        if (confirmed != selected) throw new InvalidDataException("Device ID write could not be confirmed.");
        return confirmed;
    }

    private static string NormalizeStored(string value)
    {
        if (value == null || value.Length == 0) return "";
        string normalized = value.ToUpperInvariant();
        if (!IsDevice(normalized)) throw new InvalidDataException("Invalid stored device ID.");
        return normalized;
    }

    private static string Load()
    {
        IntPtr buffer;
        if (!ReadCredential(Target, Generic, 0, out buffer))
        {
            int error = Marshal.GetLastWin32Error();
            if (error == NotFound) return null;
            throw new Win32Exception(error);
        }
        Credential credential = new Credential();
        try
        {
            credential = (Credential)Marshal.PtrToStructure(buffer, typeof(Credential));
            return ReadDevice(credential);
        }
        finally { ReleaseCredential(buffer, credential); }
    }

    private static string ReadDevice(Credential credential)
    {
        if (credential.Type != Generic || credential.TargetName != Target)
            throw new InvalidDataException("Invalid stored device ID credential.");
        if (credential.CredentialBlobSize == 0) return "";
        if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize != BlobLength)
            throw new InvalidDataException("Invalid stored device ID credential.");
        return NormalizeStored(Marshal.PtrToStringUni(credential.CredentialBlob, DeviceLength));
    }

    private static void Save(string device)
    {
        IntPtr original = IntPtr.Zero;
        IntPtr blob = IntPtr.Zero;
        Credential previous = new Credential();
        byte[] bytes = Encoding.Unicode.GetBytes(device);
        try
        {
            Credential credential;
            if (ReadCredential(Target, Generic, 0, out original))
            {
                previous = (Credential)Marshal.PtrToStructure(original, typeof(Credential));
                ReadDevice(previous);
                credential = previous;
            }
            else
            {
                int error = Marshal.GetLastWin32Error();
                if (error != NotFound) throw new Win32Exception(error);
                credential = new Credential
                {
                    Type = Generic,
                    TargetName = Target,
                    UserName = "device_id",
                    Persist = Enterprise
                };
            }

            blob = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            credential.CredentialBlob = blob;
            credential.CredentialBlobSize = (uint)bytes.Length;
            if (!WriteCredential(ref credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            if (blob != IntPtr.Zero)
            {
                for (int i = 0; i < bytes.Length; i++) Marshal.WriteByte(blob, i, 0);
                Marshal.FreeHGlobal(blob);
            }
            Array.Clear(bytes, 0, bytes.Length);
            ReleaseCredential(original, previous);
        }
    }

    private static void ReleaseCredential(IntPtr buffer, Credential credential)
    {
        if (buffer == IntPtr.Zero) return;
        if (credential.CredentialBlob != IntPtr.Zero && credential.CredentialBlobSize == BlobLength)
            for (int i = 0; i < BlobLength; i++) Marshal.WriteByte(credential.CredentialBlob, i, 0);
        FreeCredential(buffer);
    }
}
