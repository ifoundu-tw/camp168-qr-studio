using System;
using System.Threading;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Net.Sockets;

public sealed class LstRuntime : LstRuntimeContract
{
    private LstControlRelay relay;
    private LstExternalApiSettings api;
    private LstScheduleCoordinator schedule;
    private readonly ManualResetEvent stopping = new ManualResetEvent(false);
    private LstHostServices services;
    private Func<string> nativeState;
    private Func<string> ensureNative;

    public override void Start(byte[] key, string directory, LstHostServices services)
    { StartCore(key, directory, null, services, null, null, null); }

    public void StartEmbedded(byte[] key, string dataRoot, string engineRoot, LstHostServices services,
        Func<string> nativeState, Func<string> ensureNative, Func<int> nativeProcessId = null)
    {
        if (nativeState == null || ensureNative == null) throw new ArgumentNullException();
        StartCore(key, dataRoot, engineRoot, services, nativeState, ensureNative, nativeProcessId);
    }

    private void StartCore(byte[] key, string directory, string frontendRoot, LstHostServices services,
        Func<string> nativeState, Func<string> ensureNative, Func<int> nativeProcessId)
    {
        this.services = services;
        this.nativeState = nativeState;
        this.ensureNative = ensureNative;
        if (relay != null) throw new InvalidOperationException("Runtime already started.");
        string phase = "runtime.start.internal-port-17843";
        try
        {
            Func<TcpClient, bool> peer = nativeProcessId == null ? null : new Func<TcpClient, bool>(client => LstEmbeddedPeer.Authorize(client, nativeProcessId));
            relay = LstControlRelay.Start(key, frontendRoot, peer, nativeProcessId);
            phase = "runtime.start.external-port-17844";
            Func<string> refreshFrontend = frontendRoot == null ? null : new Func<string>(services.RefreshFrontend);
            api = new LstExternalApiSettings(relay, directory, services.HealthFields, services.RequestReload, nativeState, ensureNative, refreshFrontend);
            relay.SetHostHandlers(api.Health, services.RequestReload, refreshFrontend);
            schedule = new LstScheduleCoordinator(directory, () => relay.IsBusy,
                () => RunCommand("scheduled-access", 110000));
            relay.SetScheduleHandlers(schedule.Snapshot, schedule.Save, schedule.UpdateState, schedule.SnapshotFields);
        }
        catch (Exception error) { try { services.RecordDiagnostic(phase, "failed", error); } catch { } Stop(); throw; }
        finally { Array.Clear(key, 0, key.Length); }
    }

    public override void Stop()
    {
        string phase = "runtime.stop.signal";
        try
        {
            stopping.Set();
            phase = "runtime.stop.schedule";
            if (schedule != null) { schedule.Dispose(); schedule = null; }
            phase = "runtime.stop.api";
            if (api != null) { api.Dispose(); api = null; }
            phase = "runtime.stop.relay";
            if (relay != null) { relay.Dispose(); relay = null; }
        }
        catch (Exception error)
        {
            try { if (services != null) services.RecordDiagnostic(phase, "failed", error); } catch { }
            throw;
        }
    }

    public override bool TryQuiesce() { return relay != null && relay.TryQuiesce(); }
    public override void Resume() { if (relay != null) relay.Resume(); }

    public string RunCommand(string action, int budgetMs = 110000)
    {
        if (relay == null || stopping.WaitOne(0)) return "unavailable";
        if (action == "health") return relay.RunCommand(action, stopping, Math.Max(1, Math.Min(110000, budgetMs)));
        if (nativeState != null && nativeState() != "running")
        {
            if (ensureNative == null || (action != "login" && action != "ensure-access" && action != "renew-once" && action != "scheduled-access")) return "not-running";
            string state = ensureNative();
            if (state != "running") return state;
        }
        return relay.RunCommand(action, stopping, Math.Max(1, Math.Min(110000, budgetMs)));
    }

    public Dictionary<string, object> GetSettings()
    { return SettingsReply(relay == null ? "unavailable" : relay.RunManagement("settings-get", "", stopping, 15000)); }

    internal bool IsBusy { get { return relay == null || relay.IsBusy; } }
    public object GetSchedule()
    { return schedule == null ? null : new JavaScriptSerializer().DeserializeObject(schedule.Snapshot()); }

    public Dictionary<string, object> SaveLogin(string name, string password, string totp, string device)
    {
        name = (name ?? "").Trim(); password = password ?? ""; totp = totp ?? ""; device = (device ?? "").Trim().ToUpperInvariant();
        if (name.Length == 0 || name.Length > 256 || password.Length > 1024 || totp.Length > 4096 ||
            (device.Length != 0 && !LstDeviceIdentity.IsDevice(device))) return SettingsReply("invalid-settings");
        string payload = ToHex(name) + "|" + ToHex(password) + "|" + ToHex(totp) + "|" + device;
        try { return SettingsReply(relay == null ? "unavailable" : relay.RunManagement("login-save", payload, stopping, 20000)); }
        finally { payload = password = totp = null; }
    }

    public string SaveSchedule(string json)
    {
        if (schedule == null) return "unavailable";
        try { schedule.Save(json); return "saved"; }
        catch (ArgumentException) { return "invalid-settings"; }
        catch (InvalidDataException) { return "invalid-settings"; }
        catch (IOException) { return "failed"; }
        catch (UnauthorizedAccessException) { return "failed"; }
    }

    public string ApiAction(string action)
    { return api == null ? "unavailable" : api.HandleWebView(action); }

    private Dictionary<string, object> SettingsReply(string value)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal);
        Match match = Regex.Match(value ?? "", @"\Asettings--(ready|saved|busy|failed|unavailable)--((?:[a-f0-9]{2}){0,1024})--([a-f0-9]{32})?--([a-f0-9]{32})?--([01])--([01])\z");
        result["code"] = match.Success ? match.Groups[1].Value :
            value == "busy" || value == "unknown" || value == "invalid-settings" ? value : "unavailable";
        string name = "";
        if (match.Success)
        {
            byte[] raw = new byte[match.Groups[2].Length / 2];
            for (int i=0; i<raw.Length; i++) raw[i]=Byte.Parse(match.Groups[2].Value.Substring(i*2,2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            try { name = new UTF8Encoding(false, true).GetString(raw); }
            catch (DecoderFallbackException) { result["code"]="failed"; }
            finally { Array.Clear(raw,0,raw.Length); }
        }
        result["name"] = name;
        result["device"] = match.Success ? match.Groups[3].Value.ToUpperInvariant() : "";
        result["effectiveDevice"] = match.Success ? match.Groups[4].Value.ToUpperInvariant() : "";
        result["hasPassword"] = match.Success && match.Groups[5].Value == "1";
        result["hasTotp"] = match.Success && match.Groups[6].Value == "1";
        result["schedule"] = GetSchedule();
        return result;
    }

    private static string ToHex(string value)
    {
        byte[] raw = Encoding.UTF8.GetBytes(value);
        try { return BitConverter.ToString(raw).Replace("-", "").ToLowerInvariant(); }
        finally { Array.Clear(raw,0,raw.Length); }
    }
}
