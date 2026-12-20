using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal sealed class LstControlRelay : IDisposable
{
    private const string PipeName = "LstDesktop.LocalControl.v2";
    private readonly object pipeLock = new object();
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private readonly Thread worker;
    private readonly LstVaultServer server;
    private NamedPipeServerStream pipe;
    private int disposed;
    private Func<string> health;
    private Action reload;
    private Func<string> refreshFrontend;

    private LstControlRelay(byte[] pairingKey, string frontendDirectory, Func<TcpClient, bool> bootstrapPeer, Func<int> embeddedProcessId)
    {
        try
        {
            pipe = CreatePipe();
            server = LstVaultServer.Start(pairingKey, LstLoopbackBroker.Port, null, frontendDirectory, bootstrapPeer, embeddedProcessId);
            worker = new Thread(Serve) { IsBackground = true, Name = "Lei Shen Tower local control" };
            worker.Start();
        }
        catch
        {
            if (pipe != null) pipe.Dispose();
            if (server != null) server.Dispose();
            stopping.Dispose();
            throw;
        }
    }

    internal static LstControlRelay Start(byte[] key, string frontendDirectory = null, Func<TcpClient, bool> bootstrapPeer = null,
        Func<int> embeddedProcessId = null)
    {
        if (key == null || key.Length != 32) throw new ArgumentException("A pairing key is required.", "key");
        return new LstControlRelay(key, frontendDirectory, bootstrapPeer, embeddedProcessId);
    }

    internal string RunCommand(string action, WaitHandle cancellation, int budgetMs)
    {
        if (action == "health") return health == null ? "unavailable" : health();
        return server.RunCommand(action, cancellation, budgetMs);
    }

    internal string RunManagement(string action, string payload, WaitHandle cancellation, int budgetMs)
    { return server.RunManagement(action, payload, cancellation, budgetMs); }

    internal void SetHostHandlers(Func<string> health, Action reload, Func<string> refreshFrontend = null)
    { this.health = health; this.reload = reload; this.refreshFrontend = refreshFrontend; }

    internal void SetExternalApiHandler(Func<string, string> handler)
    {
        server.SetExternalApiHandler(handler);
    }

    internal string HealthFields() { return server.HealthFields(); }
    internal string SnapshotFields(string action) { return server.SnapshotFields(action); }
    internal bool IsBusy { get { return server.IsBusy; } }
    internal bool TryQuiesce() { return server.TryQuiesce(); }
    internal void Resume() { server.Resume(); }
    internal void SetScheduleHandlers(Func<string> load, Action<string> save, Action<string, long> state, Func<string> health)
    { server.SetScheduleHandlers(load, save, state, health); }

    private static NamedPipeServerStream CreatePipe()
    {
        SecurityIdentifier owner;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent()) owner = identity.User;
        if (owner == null) throw new UnauthorizedAccessException("Local account unavailable.");
        SecurityIdentifier controller = new SecurityIdentifier(HostConfig.CodexSid);
        SecurityIdentifier network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        PipeSecurity security = new PipeSecurity();
        security.SetOwner(owner);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(controller, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        var server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 128, 128, security);
        try { LstLoopbackBroker.PreventInheritance(server.SafePipeHandle.DangerousGetHandle()); return server; }
        catch { server.Dispose(); throw; }
    }

    private void Serve()
    {
        try
        {
            while (!stopping.WaitOne(0))
            {
                NamedPipeServerStream client = pipe;
                try
                {
                    IAsyncResult connection = client.BeginWaitForConnection(null, null);
                    if (!WaitFor(connection, Timeout.Infinite)) return;
                    client.EndWaitForConnection(connection);
                    HandleClient(client);
                }
                catch (IOException) { }
                finally { client.Dispose(); }

                lock (pipeLock)
                {
                    if (stopping.WaitOne(0)) return;
                    pipe = CreatePipe();
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (IOException) { }
        finally
        {
            pipe.Dispose();
            server.Dispose();
        }
    }

    private bool WaitFor(IAsyncResult operation, int timeout)
    {
        return WaitHandle.WaitAny(new WaitHandle[] { stopping, operation.AsyncWaitHandle }, timeout) == 1;
    }

    private void HandleClient(NamedPipeServerStream client)
    {
        string action = ReadCommand(client);
        bool hostRefresh = action == "refresh-ui" && refreshFrontend != null;
        string code = action == "reload-runtime" ? (reload == null ? "unavailable" : "accepted") : hostRefresh ? "accepted" : RunCommand(action, stopping, 110000);
        if (stopping.WaitOne(0)) return;
        byte[] result = Encoding.ASCII.GetBytes(code + "\n");
        IAsyncResult write = client.BeginWrite(result, 0, result.Length, null, null);
        if (!WaitFor(write, 1000)) return;
        client.EndWrite(write);
        // Dispatch after the response has been delivered to the pipe, before the caller closes it.
        // PowerShell disposes its reader immediately after the line and need not send an ACK.
        if (action == "reload-runtime" && code == "accepted") reload();
        if (hostRefresh && code == "accepted") { try { refreshFrontend(); } catch { } }

        // Wait for the client to read and close before dropping the reply.
        byte[] acknowledgement = new byte[1];
        try
        {
            IAsyncResult close = client.BeginRead(acknowledgement, 0, 1, null, null);
            if (WaitFor(close, 1000)) client.EndRead(close);
        }
        catch (IOException) { }
    }

    private string ReadCommand(NamedPipeServerStream client)
    {
        byte[] buffer = new byte[32];
        int length = 0;
        Stopwatch elapsed = Stopwatch.StartNew();
        while (length < buffer.Length)
        {
            int remaining = 3000 - (int)elapsed.ElapsedMilliseconds;
            if (remaining <= 0) return null;
            IAsyncResult read = client.BeginRead(buffer, length, buffer.Length - length, null, null);
            if (!WaitFor(read, remaining)) return null;
            int count = client.EndRead(read);
            if (count <= 0) return null;
            int newline = Array.IndexOf(buffer, (byte)'\n', length, count);
            if (newline >= 0)
            {
                if (newline != length + count - 1) return null;
                if (newline > 0 && buffer[newline - 1] == '\r') newline--;
                return Encoding.ASCII.GetString(buffer, 0, newline);
            }
            length += count;
        }
        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stopping.Set();
        lock (pipeLock) pipe.Dispose();
        if (worker.Join(5000)) stopping.Dispose();
    }
}
