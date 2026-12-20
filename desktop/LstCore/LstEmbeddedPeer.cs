using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

// First-use bootstrap is restricted to the verified native engine's WebView
// descendants. A loopback address or Origin header alone is not authorization.
internal static class LstEmbeddedPeer
{
    private const int Established=5,AddressFamilyV4=2,OwnerPidAll=5,BufferTooSmall=122;
    private const uint QueryLimitedInformation=0x1000,TokenQuery=8;
    private static readonly IntPtr InvalidHandle=new IntPtr(-1);

    [StructLayout(LayoutKind.Sequential)]
    internal struct TcpRow
    {internal uint State,LocalAddress,LocalPort,RemoteAddress,RemotePort,OwningPid;}
    [StructLayout(LayoutKind.Sequential)]
    private struct TcpTableStart {internal uint Count;internal TcpRow First;}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size,Usage,Pid;
        internal UIntPtr Heap;
        internal uint Module,Threads,Parent;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=260)]internal string Name;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime {internal uint Low,High;internal long Value {get{return ((long)High<<32)|Low;}}}
    internal sealed class ProcessRecord
    {internal int Pid,ParentPid,Session;internal long Created;internal string Sid,Image;}

    [DllImport("iphlpapi.dll",SetLastError=true)]
    private static extern uint GetExtendedTcpTable(IntPtr table,ref uint size,[MarshalAs(UnmanagedType.Bool)]bool order,int family,int tableClass,uint reserved);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags,uint pid);
    [DllImport("kernel32.dll",EntryPoint="Process32FirstW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool ProcessFirst(IntPtr snapshot,ref ProcessEntry entry);
    [DllImport("kernel32.dll",EntryPoint="Process32NextW",CharSet=CharSet.Unicode,SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool ProcessNext(IntPtr snapshot,ref ProcessEntry entry);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern IntPtr OpenProcess(uint access,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetProcessTimes(IntPtr process,out FileTime created,out FileTime exited,out FileTime kernel,out FileTime user);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool ProcessIdToSessionId(uint pid,out uint session);
    [DllImport("advapi32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool OpenProcessToken(IntPtr process,uint access,out IntPtr token);
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern uint WaitForSingleObject(IntPtr handle,uint milliseconds);

    internal static bool Authorize(TcpClient client,Func<int> verifiedNativePid)
    {
        if(client==null || verifiedNativePid==null)return false;
        try{
            var server=client.Client.LocalEndPoint as IPEndPoint;
            var peer=client.Client.RemoteEndPoint as IPEndPoint;
            if(!ValidEndpoints(server,peer) || server.Port!=17843)return false;
            int root=verifiedNativePid();if(root<=0)return false;
            int pid=ReadPeerPid(server,peer);if(pid<=0 || pid==root)return false;
            var parents=Snapshot();if(parents==null)return false;
            using(var identity=WindowsIdentity.GetCurrent())using(var process=Process.GetCurrentProcess()){
                if(identity.User==null || !ValidateLineage(root,pid,process.SessionId,identity.User.Value,
                    value=>ReadProcess(value,parents)))return false;
            }
            // Reject changes of the held native root or of the exact live TCP
            // tuple while the metadata was being collected.
            return verifiedNativePid()==root && ReadPeerPid(server,peer)==pid;
        }catch{return false;}
    }

    internal static bool ValidEndpoints(IPEndPoint server,IPEndPoint peer)
    {return server!=null && peer!=null && server.AddressFamily==AddressFamily.InterNetwork && peer.AddressFamily==AddressFamily.InterNetwork &&
        IPAddress.Loopback.Equals(server.Address) && IPAddress.Loopback.Equals(peer.Address) && server.Port>0 && peer.Port>0;}

    // Both tuples are reversed here: the accepted socket describes the server,
    // while the table row must be the client-side owner, never this API host.
    // https://learn.microsoft.com/windows/win32/api/tcpmib/ns-tcpmib-mib_tcprow_owner_pid
    internal static int SelectPeerPid(IEnumerable<TcpRow> rows,IPEndPoint server,IPEndPoint peer)
    {
        if(!ValidEndpoints(server,peer) || rows==null)return 0;
        int found=0;
        foreach(var row in rows){
            if(row.State!=Established || Port(row.LocalPort)!=peer.Port || Port(row.RemotePort)!=server.Port ||
                !Address(row.LocalAddress).Equals(peer.Address) || !Address(row.RemoteAddress).Equals(server.Address) || row.OwningPid==0 || row.OwningPid>Int32.MaxValue)continue;
            int candidate=(int)row.OwningPid;
            if(found!=0 && found!=candidate)return 0;
            found=candidate;
        }
        return found;
    }
    private static int Port(uint value){return (int)(((value&255)<<8)|((value>>8)&255));}
    private static IPAddress Address(uint value){return new IPAddress(BitConverter.GetBytes(value));}

    internal static int ReadPeerPid(IPEndPoint server,IPEndPoint peer)
    {
        uint size=0;uint result=GetExtendedTcpTable(IntPtr.Zero,ref size,false,AddressFamilyV4,OwnerPidAll,0);
        if(result!=0 && result!=BufferTooSmall)return 0;
        for(int attempt=0;attempt<3;attempt++){
            int first=Marshal.OffsetOf(typeof(TcpTableStart),"First").ToInt32(),stride=Marshal.SizeOf(typeof(TcpRow));
            if(size<first || size>4*1024*1024)return 0;
            IntPtr table=Marshal.AllocHGlobal((int)size);
            try{
                uint capacity=size;result=GetExtendedTcpTable(table,ref size,false,AddressFamilyV4,OwnerPidAll,0);
                if(result==BufferTooSmall)continue;
                if(result!=0 || size>capacity)return 0;
                uint count=(uint)Marshal.ReadInt32(table);
                if(count>(capacity-first)/stride)return 0;
                var rows=new List<TcpRow>((int)count);
                for(int i=0;i<count;i++)rows.Add((TcpRow)Marshal.PtrToStructure(IntPtr.Add(table,first+i*stride),typeof(TcpRow)));
                return SelectPeerPid(rows,server,peer);
            }finally{Marshal.FreeHGlobal(table);}
        }
        return 0;
    }

    internal static bool ValidateLineage(int root,int peer,int session,string sid,Func<int,ProcessRecord> read)
    {
        if(root<=0 || peer<=0 || root==peer || session<0 || String.IsNullOrEmpty(sid) || read==null)return false;
        var native=read(root);
        if(!Record(native,root,session,sid) || !String.Equals(native.Image,"lst-desktop.exe",StringComparison.OrdinalIgnoreCase))return false;
        var seen=new HashSet<int>();long childCreated=Int64.MaxValue;int current=peer;
        for(int depth=0;depth<16;depth++){
            if(current<=0 || !seen.Add(current))return false;
            var process=read(current);
            if(!Record(process,current,session,sid) || process.Created<native.Created || process.Created>childCreated)return false;
            if(current==root)return process.Created==native.Created;
            if(!String.Equals(process.Image,"msedgewebview2.exe",StringComparison.OrdinalIgnoreCase))return false;
            childCreated=process.Created;current=process.ParentPid;
        }
        return false;
    }
    private static bool Record(ProcessRecord process,int pid,int session,string sid)
    {return process!=null && process.Pid==pid && process.Session==session && process.Created>0 && String.Equals(process.Sid,sid,StringComparison.Ordinal);}

    // Toolhelp's process-only snapshot avoids reading another process's memory.
    // https://learn.microsoft.com/windows/win32/api/tlhelp32/ns-tlhelp32-processentry32
    private static Dictionary<int,ProcessEntry> Snapshot()
    {
        IntPtr snapshot=CreateToolhelp32Snapshot(2,0);if(snapshot==IntPtr.Zero || snapshot==InvalidHandle)return null;
        try{
            var result=new Dictionary<int,ProcessEntry>();var entry=new ProcessEntry {Size=(uint)Marshal.SizeOf(typeof(ProcessEntry))};
            if(!ProcessFirst(snapshot,ref entry))return null;
            do{if(entry.Pid>0 && entry.Pid<=Int32.MaxValue)result[(int)entry.Pid]=entry;entry.Size=(uint)Marshal.SizeOf(typeof(ProcessEntry));}while(ProcessNext(snapshot,ref entry));
            return result;
        }finally{CloseHandle(snapshot);}
    }
    private static ProcessRecord ReadProcess(int pid,Dictionary<int,ProcessEntry> snapshot)
    {
        ProcessEntry entry;if(pid<=0 || !snapshot.TryGetValue(pid,out entry) || entry.Parent>Int32.MaxValue)return null;
        IntPtr process=OpenProcess(QueryLimitedInformation|0x100000,false,(uint)pid);if(process==IntPtr.Zero)return null;
        IntPtr token=IntPtr.Zero;
        try{
            FileTime created,exited,kernel,user;uint session;
            if(WaitForSingleObject(process,0)!=258 || !GetProcessTimes(process,out created,out exited,out kernel,out user) || created.Value<=0 ||
                !ProcessIdToSessionId((uint)pid,out session) || session>Int32.MaxValue || !OpenProcessToken(process,TokenQuery,out token))return null;
            using(var identity=new WindowsIdentity(token)){
                if(identity.User==null)return null;
                return new ProcessRecord {Pid=pid,ParentPid=(int)entry.Parent,Session=(int)session,Created=created.Value,Sid=identity.User.Value,Image=Path.GetFileName(entry.Name)};
            }
        }finally{if(token!=IntPtr.Zero)CloseHandle(token);CloseHandle(process);}
    }
}
