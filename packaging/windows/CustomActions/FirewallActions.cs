using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using WixToolset.Dtf.WindowsInstaller;

namespace EtherBus.CustomActions;

public static class FirewallActions
{
    private const string PrivateRuleName = "EtherBus Service (UDP 3245 Gamepad Slots)";
    private const string DomainRuleName = "EtherBus Gamepad (Domain)";
    private static readonly string[] ManagedRuleNames =
    [
        PrivateRuleName,
        DomainRuleName
    ];

    [CustomAction]
    public static ActionResult PrepareFirewallRollback(Session session) => Run(session, policy =>
    {
        string productCode = Guid.Parse(session["ProductCode"]).ToString("B");
        string executable = GetServiceExecutablePath();
        var plan = new FirewallPlan();

        foreach (string ruleName in ManagedRuleNames)
        {
            var existingBackups = policy.FindBackupsForRule(ruleName, executable);
            object original = policy.Find(ruleName);
            try
            {
                if (existingBackups.Count > 0)
                {
                    if (original == null)
                    {
                        throw new InvalidOperationException(
                            $"An EtherBus firewall backup ('{existingBackups[0].Name}') remains from earlier setup without a live replacement rule for '{ruleName}'. Recover that rule before retrying.");
                    }

                    ValidateOwnedRule(original, ruleName, executable);
                    foreach (var backup in existingBackups)
                    {
                        if (backup.Enabled || !backup.IsOwned)
                        {
                            throw new InvalidOperationException(
                                $"An unexpected EtherBus firewall backup ('{backup.Name}') remains from earlier setup. Recover or remove it before retrying.");
                        }

                        session.Log(
                            "Found stale disabled firewall backup '{0}' alongside valid live rule '{1}'; scheduling safe cleanup.",
                            backup.Name, ruleName);
                        plan.StaleBackups.Add(new StaleBackupEntry
                        {
                            RuleName = ruleName,
                            BackupName = backup.Name
                        });
                    }
                }

                if (original != null)
                {
                    ValidateOwnedRule(original, ruleName, executable);
                    dynamic rule = original;
                    plan.Rules.Add(new FirewallRuleEntry
                    {
                        RuleName = ruleName,
                        BackupName = ruleName + " backup " + productCode,
                        Enabled = (bool)rule.Enabled
                    });
                }
            }
            finally
            {
                Release(original);
            }
        }

        if (plan.Rules.Count == 0 && plan.StaleBackups.Count == 0)
        {
            return ActionResult.Success;
        }

        string data = new CustomActionData { ["plan"] = SerializePlan(plan) }.ToString();
        session["StageFirewallRule"] = data;
        session["RollbackFirewallRule"] = data;
        session["CommitFirewallRule"] = data;
        return ActionResult.Success;
    });

    [CustomAction]
    public static ActionResult StageFirewallRule(Session session) => Run(session, policy =>
    {
        var plan = DeserializePlan(session.CustomActionData["plan"]);
        string executable = GetServiceExecutablePath();

        foreach (var stale in plan.StaleBackups)
        {
            object live = policy.Find(stale.RuleName) ?? throw new InvalidOperationException(
                    $"Cannot remove stale firewall backup '{stale.BackupName}' because live rule '{stale.RuleName}' is missing.");
            try
            {
                ValidateOwnedRule(live, stale.RuleName, executable);
            }
            finally
            {
                Release(live);
            }

            object backupObj = policy.Find(stale.BackupName);
            if (backupObj == null)
            {
                continue;
            }

            try
            {
                dynamic backupRule = backupObj;
                if ((bool)backupRule.Enabled || !IsOwnedRule(backupObj, executable))
                {
                    throw new InvalidOperationException(
                        $"Stale firewall backup '{stale.BackupName}' changed unexpectedly before cleanup.");
                }
            }
            finally
            {
                Release(backupObj);
            }

            policy.TryRemove(stale.BackupName);
            session.Log("Removed stale disabled firewall backup '{0}'.", stale.BackupName);
        }

        foreach (var entry in plan.Rules)
        {
            object original = policy.Find(entry.RuleName) ?? throw new InvalidOperationException($"The firewall rule '{entry.RuleName}' changed during setup.");
            try
            {
                ValidateOwnedRule(original, entry.RuleName, executable);
                dynamic rule = original;
                rule.Name = entry.BackupName;
                rule.Enabled = false;
            }
            finally
            {
                Release(original);
            }
        }

        return ActionResult.Success;
    });

    [CustomAction]
    public static ActionResult RollbackFirewallRule(Session session) => Run(session, policy =>
    {
        var plan = DeserializePlan(session.CustomActionData["plan"]);
        Exception firstError = null;

        foreach (var entry in plan.Rules)
        {
            object staged = null;
            try
            {
                staged = policy.Find(entry.BackupName);
                if (staged == null)
                {
                    continue;
                }

                policy.TryRemove(entry.RuleName);
                dynamic rule = staged;
                rule.Name = entry.RuleName;
                rule.Enabled = entry.Enabled;
            }
            catch (Exception ex)
            {
                session.Log("Could not restore firewall rule '{0}' from backup '{1}': {2}", entry.RuleName, entry.BackupName, ex.Message);
                firstError ??= ex;
            }
            finally
            {
                Release(staged);
            }
        }

        if (firstError != null)
        {
            throw firstError;
        }

        return ActionResult.Success;
    });

    [CustomAction]
    public static ActionResult CommitFirewallRule(Session session) => Run(session, policy =>
    {
        var plan = DeserializePlan(session.CustomActionData["plan"]);
        string executable = GetServiceExecutablePath();

        // Validate every replacement rule before deleting any backup so a partial failure preserves full rollback state.
        foreach (var entry in plan.Rules)
        {
            object replacement = policy.Find(entry.RuleName);
            if (replacement == null)
            {
                session.Log(
                    "Replacement firewall rule '{0}' was not found during commit; preserving all backups.",
                    entry.RuleName);
                return ActionResult.Failure;
            }

            try
            {
                if (!IsOwnedRule(replacement, executable))
                {
                    session.Log(
                        "Replacement firewall rule '{0}' has unexpected ownership or ports during commit; preserving all backups.",
                        entry.RuleName);
                    return ActionResult.Failure;
                }
            }
            finally
            {
                Release(replacement);
            }
        }

        foreach (var entry in plan.Rules)
        {
            try
            {
                policy.TryRemove(entry.BackupName);
            }
            catch (Exception ex)
            {
                session.Log(
                    "Could not remove disabled firewall backup '{0}' during commit: {1}. It will be cleaned up on the next repair or upgrade.",
                    entry.BackupName, ex.Message);
                using var warning = new Record(0)
                {
                    FormatString = $"EtherBus installed its replacement firewall rule '{entry.RuleName}', but could not remove disabled backup '{entry.BackupName}'. It will be cleaned up on the next repair or upgrade."
                };
                session.Message(InstallMessage.Warning, warning);
            }
        }

        return ActionResult.Success;
    });

    private static string GetServiceExecutablePath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "EtherBus", "EtherBus.Service.exe");

    private static bool IsOwnedRule(object ruleObject, string executable)
    {
        dynamic rule = ruleObject;
        return string.Equals((string)rule.ApplicationName, executable, StringComparison.OrdinalIgnoreCase)
            && (int)rule.Protocol == 17
            && string.Equals((string)rule.LocalPorts, "3245", StringComparison.Ordinal);
    }

    private static void ValidateOwnedRule(object ruleObject, string ruleName, string executable)
    {
        if (!IsOwnedRule(ruleObject, executable))
        {
            throw new InvalidOperationException(
                $"The existing EtherBus firewall rule '{ruleName}' has conflicting ownership or ports.");
        }
    }

    private static bool IsBackupNameForRule(string candidateName, string ruleName)
    {
        if (string.IsNullOrEmpty(candidateName))
        {
            return false;
        }

        string prefix = ruleName + " backup ";
        if (!candidateName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string suffix = candidateName.Substring(prefix.Length);
        return Guid.TryParseExact(suffix, "B", out _);
    }

    private static string SerializePlan(FirewallPlan plan)
    {
        using var output = new MemoryStream();
        new DataContractJsonSerializer(typeof(FirewallPlan)).WriteObject(output, plan);
        return Convert.ToBase64String(output.ToArray());
    }

    private static FirewallPlan DeserializePlan(string encoded)
    {
        using var input = new MemoryStream(Convert.FromBase64String(encoded));
        var plan = (FirewallPlan)new DataContractJsonSerializer(typeof(FirewallPlan)).ReadObject(input);
        plan.Rules ??= new List<FirewallRuleEntry>();
        plan.StaleBackups ??= new List<StaleBackupEntry>();
        return plan;
    }

    private static ActionResult Run(Session session, Func<FirewallPolicy, ActionResult> operation)
    {
        try
        {
            using var policy = new FirewallPolicy();
            return operation(policy);
        }
        catch (Exception ex)
        {
            session.Log("EtherBus firewall migration failed: {0}", ex.Message);
            return ActionResult.Failure;
        }
    }

    private static void Release(object value)
    {
        if (value != null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    private sealed class BackupRuleInfo
    {
        public string Name { get; set; }
        public bool Enabled { get; set; }
        public bool IsOwned { get; set; }
    }

    [DataContract]
    public sealed class FirewallPlan
    {
        [DataMember] public List<FirewallRuleEntry> Rules { get; set; } = new();
        [DataMember] public List<StaleBackupEntry> StaleBackups { get; set; } = new();
    }

    [DataContract]
    public sealed class FirewallRuleEntry
    {
        [DataMember] public string RuleName { get; set; }
        [DataMember] public string BackupName { get; set; }
        [DataMember] public bool Enabled { get; set; }
    }

    [DataContract]
    public sealed class StaleBackupEntry
    {
        [DataMember] public string RuleName { get; set; }
        [DataMember] public string BackupName { get; set; }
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

        public void TryRemove(string name)
        {
            try { Rules.Remove(name); }
            catch (COMException ex) when ((uint)ex.ErrorCode == 0x80070002) { }
            catch (FileNotFoundException ex) when (ex.FileName == null && (uint)ex.HResult == 0x80070002) { }
        }

        public List<BackupRuleInfo> FindBackupsForRule(string ruleName, string executable)
        {
            var matches = new List<BackupRuleInfo>();
            var enumerable = (IEnumerable)Rules;
            var enumerator = enumerable.GetEnumerator();
            try
            {
                while (enumerator.MoveNext())
                {
                    object current = enumerator.Current;
                    try
                    {
                        if (current == null)
                        {
                            continue;
                        }

                        dynamic rule = current;
                        string candidateName = (string)rule.Name;
                        if (!IsBackupNameForRule(candidateName, ruleName))
                        {
                            continue;
                        }

                        matches.Add(new BackupRuleInfo
                        {
                            Name = candidateName,
                            Enabled = (bool)rule.Enabled,
                            IsOwned = IsOwnedRule(current, executable)
                        });
                    }
                    finally
                    {
                        Release(current);
                    }
                }
            }
            finally
            {
                if (enumerator is IDisposable disposable)
                {
                    disposable.Dispose();
                }

                Release(enumerator);
            }

            return matches;
        }

        public void Dispose()
        {
            Release((object)Rules);
            Release(_policy);
        }
    }
}
