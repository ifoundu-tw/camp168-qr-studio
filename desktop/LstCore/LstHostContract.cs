using System;

// This contract is built into the fixed host executable. Runtime DLLs reference that executable.
public abstract class LstRuntimeContract : MarshalByRefObject
{
    public abstract void Start(byte[] pairingKey, string directory, LstHostServices services);
    public abstract void Stop();
    public abstract bool TryQuiesce();
    public abstract void Resume();
    public override object InitializeLifetimeService() { return null; }
}

public abstract class LstHostServices : MarshalByRefObject
{
    public abstract string HealthFields();
    public abstract void RequestReload();
    public virtual string RefreshFrontend() { return null; }
    public virtual void RecordDiagnostic(string phase, string state, Exception error) { }
    public override object InitializeLifetimeService() { return null; }
}
