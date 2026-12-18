using System.Text;

namespace EtherBus.Core;

public sealed record UsbUevent(
    string Action,
    string Subsystem,
    string DevType,
    string DevPath);

/// <summary>
/// Pure parser for Linux kernel `NETLINK_KOBJECT_UEVENT` (`lib/kobject_uevent.c`)
/// NUL-delimited `KEY=VALUE` datagrams. Filters strictly to USB device lifecycle events
/// so unrelated kernel subsystems never wake host reconciliation.
/// </summary>
public static class LinuxUeventParser
{
    public static Result<UsbUevent> Parse(ReadOnlySpan<byte> datagram)
    {
        if (datagram.IsEmpty)
        {
            return Result<UsbUevent>.Fail("UEVENT_EMPTY", "Empty netlink uevent datagram.");
        }

        string? action = null;
        string? subsystem = null;
        string? devType = null;
        string? devPath = null;

        int offset = 0;
        while (offset < datagram.Length)
        {
            int end = datagram[offset..].IndexOf((byte)0);
            var slice = end < 0 ? datagram[offset..] : datagram.Slice(offset, end);
            offset = end < 0 ? datagram.Length : offset + end + 1;

            if (slice.IsEmpty)
            {
                continue;
            }

            int eq = slice.IndexOf((byte)'=');
            if (eq <= 0)
            {
                continue;
            }

            string key = Encoding.ASCII.GetString(slice[..eq]);
            string val = Encoding.UTF8.GetString(slice[(eq + 1)..]);

            switch (key)
            {
                case "ACTION":
                    action = val;
                    break;
                case "SUBSYSTEM":
                    subsystem = val;
                    break;
                case "DEVTYPE":
                    devType = val;
                    break;
                case "DEVPATH":
                    devPath = val;
                    break;
            }
        }

        if (string.IsNullOrEmpty(action) || string.IsNullOrEmpty(subsystem))
        {
            return Result<UsbUevent>.Fail("UEVENT_INCOMPLETE", "Uevent missing ACTION or SUBSYSTEM.");
        }

        return Result<UsbUevent>.Ok(new UsbUevent(
            Action: action,
            Subsystem: subsystem,
            DevType: devType ?? string.Empty,
            DevPath: devPath ?? string.Empty));
    }

    /// <summary>
    /// Returns true if and only if the uevent represents a physical USB device lifecycle change
    /// (excluding virtual `vhci_hcd` devices and non-USB subsystems).
    /// </summary>
    public static bool IsRelevantPhysicalUsbEvent(ReadOnlySpan<byte> datagram)
    {
        var parsed = Parse(datagram);
        if (!parsed.IsSuccess)
        {
            return false;
        }

        var ev = parsed.Value!;
        if (!string.Equals(ev.Subsystem, "usb", StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.Equals(ev.DevType, "usb_device", StringComparison.Ordinal))
        {
            return false;
        }

        if (ev.DevPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            return false;
        }

        return ev.Action is "add" or "remove" or "bind" or "unbind" or "change";
    }

    /// <summary>
    /// Returns true when the uevent represents a physical input device add/remove/change
    /// (excluding /virtual/input/ uinput nodes and /vhci_hcd. virtual USB imports).
    /// </summary>
    public static bool IsRelevantPhysicalInputEvent(ReadOnlySpan<byte> datagram)
    {
        var parsed = Parse(datagram);
        if (!parsed.IsSuccess)
        {
            return false;
        }

        var ev = parsed.Value!;
        if (!string.Equals(ev.Subsystem, "input", StringComparison.Ordinal))
        {
            return false;
        }

        if (ev.DevPath.Contains("/virtual/input/", StringComparison.Ordinal) ||
            ev.DevPath.Contains("/vhci_hcd.", StringComparison.Ordinal))
        {
            return false;
        }

        return ev.Action is "add" or "remove" or "change";
    }
}
