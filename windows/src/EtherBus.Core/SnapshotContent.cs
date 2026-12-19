namespace EtherBus.Core;

public static class SnapshotContent
{
    public static bool SettingsEqual(ServiceConfig? left, ServiceConfig? right) =>
        left is null || right is null ? left == right
            : left with { GamepadSlots = null, HostNicknames = null } == right with { GamepadSlots = null, HostNicknames = null }
                && (left.GamepadSlots ?? []).SequenceEqual(right.GamepadSlots ?? [])
                && HostNicknamePolicy.AreEqual(left.HostNicknames, right.HostNicknames);

    public static bool Equal(ServiceSnapshot left, ServiceSnapshot right) =>
        left.ServicePid == right.ServicePid &&
        left.ServiceAccount == right.ServiceAccount &&
        left.IsStreamActive == right.IsStreamActive &&
        left.IsPowerSuspended == right.IsPowerSuspended &&
        string.Equals(left.PortEnumerationError, right.PortEnumerationError, StringComparison.Ordinal) &&
        SettingsEqual(left.Config, right.Config) &&
        left.Favorites.SequenceEqual(right.Favorites) &&
        left.AttachedDevices.Select(d => d with { AttachedAtUtc = default })
            .SequenceEqual(right.AttachedDevices.Select(d => d with { AttachedAtUtc = default })) &&
        left.DiscoveredHosts.Count == right.DiscoveredHosts.Count &&
        left.DiscoveredHosts.Zip(right.DiscoveredHosts).All(pair =>
            pair.First.ServerIp == pair.Second.ServerIp &&
            pair.First.Devices.OrderBy(d => d.BusId, StringComparer.Ordinal)
                .SequenceEqual(pair.Second.Devices.OrderBy(d => d.BusId, StringComparer.Ordinal)) &&
            (pair.First.Gamepads ?? []).OrderBy(g => g.DeviceKey, StringComparer.Ordinal)
                .SequenceEqual((pair.Second.Gamepads ?? []).OrderBy(g => g.DeviceKey, StringComparer.Ordinal)));
}
