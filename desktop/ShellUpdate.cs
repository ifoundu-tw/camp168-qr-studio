using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

// Only the executable host starts a shell update. The worker never receives a
// URL, an arbitrary command or a request file that could be replayed later.
internal static class ShellUpdate
{
    private const string WorkerName = "studio.updater.exe";
    private const string Session = "CAMP168_SHELL_SESSION";

    [DllImport("kernel32.dll", SetLastError=true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe,out uint pid);

    private static string Digest(string path)
    {
        using (var file=File.OpenRead(path))
        using (var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
    }

    private static string Folder(string target,string nonce)
    {
        return Path.Combine(Path.GetDirectoryName(target),".camp168-shell-"+nonce);
    }

    private static bool Regular(string path)
    {
        return (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0;
    }

    private static void RemoveWorker(string folder,string hash)
    {
        try {
            if (!Directory.Exists(folder) || !Regular(folder)) return;
            string path=Path.Combine(folder,WorkerName);
            if (File.Exists(path) && Regular(path) && Digest(path)==hash) File.Delete(path);
            Directory.Delete(folder,false);
        } catch (IOException) { }
          catch (UnauthorizedAccessException) { }
    }

    internal static Task StartAsync(string target,string payload,UpdateService.Release release)
    {
        return Task.Run(()=>Start(target,payload,release));
    }

    private static void Start(string target,string payload,UpdateService.Release release)
    {
        var host=typeof(ShellUpdate).Assembly;
        if (!String.Equals(target,host.Location,StringComparison.OrdinalIgnoreCase) ||
            !Regular(Path.GetDirectoryName(target)) || NativeUpdate.Verify(target,payload,release)!=null)
            throw new InvalidDataException();

        string nonce=Guid.NewGuid().ToString("N");
        string folder=Folder(target,nonce);
        string worker=Path.Combine(folder,WorkerName);
        byte[] bytes=StudioPackageReader.Embedded(host,WorkerName,1024*1024);
        string hash;
        using (var sha=SHA256.Create()) hash=BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-","");
        using (var self=Process.GetCurrentProcess())
        using (var pipe=new NamedPipeServerStream("Camp168.Shell."+nonce,PipeDirection.InOut,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous)) {
            string image=self.MainModule.FileName;
            string previous=Digest(target);
            string imageHash=previous;
            if (!String.Equals(image,target,StringComparison.OrdinalIgnoreCase)) {
                string retired=Path.Combine(Path.GetDirectoryName(target),".camp168-ota");
                if (!String.Equals(Path.GetDirectoryName(image),retired,StringComparison.OrdinalIgnoreCase) ||
                    !Regex.IsMatch(Path.GetFileName(image),@"\A[A-F0-9]{64}\.tmp\z") ||
                    !Regular(retired) || !Regular(image)) throw new InvalidDataException();
                imageHash=Digest(image);
                if (imageHash!=Path.GetFileNameWithoutExtension(image)) throw new InvalidDataException();
            }
            string request=new JavaScriptSerializer().Serialize(new {
                nonce, product=Program.UpdateProductName, pid=self.Id, started=self.StartTime.ToUniversalTime().Ticks,
                target, previous, image, imageHash, payload, version=release.Version.ToString(),
                hash=release.Hash.ToUpperInvariant(), size=release.Size
            });
            if (Directory.Exists(folder)) throw new IOException();
            Directory.CreateDirectory(folder);
            Process child=null;
            bool accepted=false;
            try {
                if (!Regular(folder)) throw new InvalidDataException();
                using (var file=new FileStream(worker,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    file.Write(bytes,0,bytes.Length);
                using (var held=File.OpenRead(worker)) {
                    if (!Regular(worker) || Digest(worker)!=hash) throw new InvalidDataException();
                    child=Process.Start(new ProcessStartInfo(worker){UseShellExecute=false,WorkingDirectory=folder});
                }
                if (child==null) throw new IOException();
                var connection=pipe.BeginWaitForConnection(null,null);
                var timer=Stopwatch.StartNew();
                while (!connection.AsyncWaitHandle.WaitOne(100))
                    if (child.HasExited || timer.Elapsed.TotalSeconds>20) throw new TimeoutException();
                pipe.EndWaitForConnection(connection);
                uint client;
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out client) || client!=child.Id)
                    throw new InvalidDataException();
                var writer=new StreamWriter(pipe,new UTF8Encoding(false)){AutoFlush=true};
                writer.WriteLine(request);
                var reader=new StreamReader(pipe,Encoding.UTF8);
                var reply=reader.ReadLineAsync();
                if (!reply.Wait(30000) || reply.Result!="ready" || child.HasExited) throw new IOException();
                writer.WriteLine("commit");
                var acknowledged=reader.ReadLineAsync();
                if (!acknowledged.Wait(5000) || acknowledged.Result!="committed" || child.HasExited) throw new IOException();
                accepted=true;
            } finally {
                try {
                    if (!accepted) {
                        pipe.Dispose();
                        // A lost commit acknowledgement can leave our child
                        // waiting for us. The owner has not been told to close,
                        // so this worker cannot have begun replacing anything.
                        if (child!=null && !child.WaitForExit(3000)) {
                            try { child.Kill(); }
                            catch (InvalidOperationException) { if (!child.HasExited) throw; }
                            catch (System.ComponentModel.Win32Exception) { if (!child.HasExited) throw; }
                            child.WaitForExit();
                        }
                        RemoveWorker(folder,hash);
                    }
                } finally { if (child!=null) child.Dispose(); }
            }
        }
    }

    // Called once after the new shell actually loaded its first surface.
    // Windows pins the running updater, so its verified file is removed here
    // after the updater exits. Never enumerate, recurse or delete other files.
    internal static bool IsRestart(string target)
    {
        return Handshake(target,false);
    }

    internal static void NotifyReady(string target)
    {
        Handshake(target,true);
    }

    private static bool Handshake(string target,bool notify)
    {
        string value=Environment.GetEnvironmentVariable(Session);
        if (String.IsNullOrEmpty(value) || !String.Equals(target,typeof(ShellUpdate).Assembly.Location,
            StringComparison.OrdinalIgnoreCase)) return false;
        var parts=value.Split(':');
        int pid;
        if (parts.Length!=3 || !Regex.IsMatch(parts[0],@"\A[a-f0-9]{32}\z") ||
            !Int32.TryParse(parts[1],out pid) || pid<=0 || !Regex.IsMatch(parts[2],@"\A[A-F0-9]{64}\z")) return false;
        string folder=Folder(target,parts[0]);
        string worker=Path.Combine(folder,WorkerName);
        Process updater=null;
        bool cleaning=false;
        try {
            updater=Process.GetProcessById(pid);
            if (updater.Handle==IntPtr.Zero || !String.Equals(updater.MainModule.FileName,worker,StringComparison.OrdinalIgnoreCase) ||
                !Regular(folder) || !Regular(worker) || Digest(worker)!=parts[2]) return false;
            using (var ready=EventWaitHandle.OpenExisting(@"Local\Camp168.Started."+parts[0])) {
                if (!notify) return true;
                Environment.SetEnvironmentVariable(Session,null);
                ready.Set();
            }
            Task.Run(()=>{
                using (updater) {
                    try { if (updater.WaitForExit(30000)) RemoveWorker(folder,parts[2]); }
                    catch (InvalidOperationException) { }
                }
            });
            cleaning=true;
            return true;
        } catch (ArgumentException) { }
          catch (InvalidOperationException) { }
          catch (System.ComponentModel.Win32Exception) { }
          catch (IOException) { }
          catch (UnauthorizedAccessException) { }
          catch (WaitHandleCannotBeOpenedException) { }
        finally { if (updater!=null && !cleaning) updater.Dispose(); }
        return false;
    }
}
