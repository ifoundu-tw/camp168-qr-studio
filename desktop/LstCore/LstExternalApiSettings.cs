using System;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;

internal sealed class LstExternalApiSettings : IDisposable
{
    private readonly object gate = new object();
    private readonly LstControlRelay relay;
    private readonly LstExternalClients keys;
    private readonly string directory;
    private LstExternalApi api;
    private bool disposed;
    private readonly Func<string> hostFields;
    private readonly Action reload;
    private readonly Func<string> nativeState;
    private readonly Func<string> ensureNative;
    private readonly Func<string> refreshFrontend;

    internal LstExternalApiSettings(LstControlRelay relay, string directory, Func<string> hostFields = null, Action reload = null,
        Func<string> nativeState = null, Func<string> ensureNative = null, Func<string> refreshFrontend = null)
    {
        this.relay = relay;
        this.directory = directory;
        this.hostFields = hostFields;
        this.reload = reload;
        this.nativeState = nativeState ?? (() => LstDesktopStartup.Probe(directory));
        this.ensureNative = ensureNative;
        this.refreshFrontend = refreshFrontend;
        keys = new LstExternalClients(Path.Combine(directory, "lst-external-api.dpapi"));
        if (keys.Enabled && keys.HasKey)
        {
            StartListener();
        }
        relay.SetExternalApiHandler(HandleWebView);
    }

    private void StartListener()
    {
        if (api == null) api = new LstExternalApi(keys.Authorize, Dispatch, LstExternalApi.DefaultPort,
            Health, reload, relay.SnapshotFields, refreshFrontend);
    }

    internal string Health()
    {
        string state = nativeState();
        return "{\"code\":\"health\",\"apiBuild\":\"v2.5.0\",\"nativeState\":\"" + state + "\"," +
            relay.HealthFields() + (hostFields == null ? "" : "," + hostFields()) + "}";
    }

    private string Dispatch(string action, WaitHandle cancellation, int budgetMs)
    {
        if (cancellation.WaitOne(0)) return "unavailable";
        string state = nativeState();
        if (state != "running" && ensureNative != null &&
            (action == "login" || action == "ensure-access" || action == "renew-once" || action == "scheduled-access"))
            state = ensureNative();
        return state == "running" ? relay.RunCommand(action, cancellation, budgetMs) : state;
    }

    private void StopListener()
    {
        if (api == null) return;
        api.Dispose();
        api = null;
    }

    internal string HandleWebView(string action)
    {
        lock (gate)
        {
            if (disposed) return "unavailable";
            try
            {
                switch (action)
                {
                    case "status": return !keys.HasKey ? "missing" : api == null ? "disabled" : "ready";
                    case "generate": return Enable();
                    case "copy": return CopyKey(keys.ReadKey());
                    case "revoke":
                        if (!keys.HasKey) return "missing";
                        keys.Revoke();
                        StopListener();
                        return "revoked";
                    default: return "unavailable";
                }
            }
            catch (SocketException) { return "unavailable"; }
            catch (IOException) { return "failed"; }
            catch (UnauthorizedAccessException) { return "failed"; }
            catch (CryptographicException) { return "failed"; }
        }
    }

    private string Enable()
    {
        if (api != null && keys.Enabled && keys.HasKey) return "ready";
        bool existingKey = keys.HasKey;
        StartListener();
        try
        {
            if (existingKey)
            {
                keys.SetEnabled(true);
                return "ready";
            }
            keys.RotateKey(true);
            return "generated";
        }
        catch
        {
            StopListener();
            throw;
        }
    }

    private static string CopyKey(string key)
    {
        if (key == null) return "missing";
        bool copied = false;
        Thread clipboard = new Thread(delegate()
        {
            try
            {
                DataObject data = new DataObject();
                data.SetText(key, TextDataFormat.UnicodeText);
                Clipboard.SetDataObject(data, true, 3, 100);
                copied = true;
            }
            catch (ExternalException) { }
        }) { IsBackground = true };
        clipboard.SetApartmentState(ApartmentState.STA);
        clipboard.Start();
        return clipboard.Join(1800) && copied ? "copied" : "failed";
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            relay.SetExternalApiHandler(null);
            StopListener();
        }
    }
}
