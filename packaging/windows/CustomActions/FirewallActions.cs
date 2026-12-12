using System;
using System.IO;
using System.Runtime.InteropServices;
using WixToolset.Dtf.WindowsInstaller;

namespace EtherBus.CustomActions;

public static class FirewallActions
{
    private const string RuleName = "EtherBus Service (UDP 3245 Gamepad Slots)";

    [CustomAction]
    public static ActionResult PrepareFirewallRollback(Session session) => Run(session, policy =>
    {
        var backup = RuleName + " backup " + Guid.Parse(session["ProductCode"]).ToString("B");
        object staged = policy.Find(backup);
        if (staged != null)
        {
            Release(staged);
            throw new InvalidOperationException("An EtherBus firewall backup remains from earlier setup. Recover that rule before retrying.");
        }
        object original = policy.Find(RuleName);
        if (original == null) return;
        try
        {
            dynamic rule = original;
            var executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "EtherBus.Service.exe");
            if (!string.Equals((string)rule.ApplicationName, executable, StringComparison.OrdinalIgnoreCase) ||
                (int)rule.Protocol != 17 || (string)rule.LocalPorts != "3245")
                throw new InvalidOperationException("The existing EtherBus firewall rule has conflicting ownership or ports.");
            var data = new CustomActionData { ["Backup"] = backup, ["Enabled"] = ((bool)rule.Enabled).ToString() }.ToString();
            session["StageFirewallRule"] = data;
            session["RollbackFirewallRule"] = data;
            session["CommitFirewallRule"] = data;
        }
        finally { Release(original); }
    });

    [CustomAction]
    public static ActionResult StageFirewallRule(Session session) => Run(session, policy =>
    {
        object original = policy.Find(RuleName);
        if (original == null) throw new InvalidOperationException("The firewall rule changed during setup.");
        try
        {
            dynamic rule = original;
            rule.Name = session.CustomActionData["Backup"];
            rule.Enabled = false;
        }
        finally { Release(original); }
    });

    [CustomAction]
    public static ActionResult RollbackFirewallRule(Session session) => Run(session, policy =>
    {
        object staged = policy.Find(session.CustomActionData["Backup"]);
        if (staged == null) return;
        try
        {
            policy.Rules.Remove(RuleName);
            dynamic rule = staged;
            rule.Name = RuleName;
            rule.Enabled = bool.Parse(session.CustomActionData["Enabled"]);
        }
        finally { Release(staged); }
    });

    [CustomAction]
    public static ActionResult CommitFirewallRule(Session session) => Run(session, policy =>
        policy.Rules.Remove(session.CustomActionData["Backup"]));

    private static ActionResult Run(Session session, Action<FirewallPolicy> operation)
    {
        try
        {
            using var policy = new FirewallPolicy();
            operation(policy);
            return ActionResult.Success;
        }
        catch (Exception ex)
        {
            session.Log("EtherBus firewall migration failed: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    private static void Release(object value)
    {
        if (value != null) Marshal.FinalReleaseComObject(value);
    }

    private sealed class FirewallPolicy : IDisposable
    {
        private readonly object _policy;
        public dynamic Rules { get; }

        public FirewallPolicy()
        {
            _policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true));
            try { Rules = ((dynamic)_policy).Rules; }
            catch { Release(_policy); throw; }
        }

        public object Find(string name)
        {
            try { return Rules.Item(name); }
            catch (COMException ex) when ((uint)ex.ErrorCode == 0x80070002) { return null; }
            catch (FileNotFoundException ex) when (ex.FileName == null && (uint)ex.HResult == 0x80070002) { return null; }
        }

        public void Dispose()
        {
            Release((object)Rules);
            Release(_policy);
        }
    }
}
