#:property AllowUnsafeBlocks=true
#:property PublishAot=false

using System.Diagnostics;
using System.Runtime.InteropServices;

if (args is ["--help"] or ["-h"])
{
    Console.WriteLine("Usage: dotnet run --file windows\\scripts\\Monitor-Gamepads.cs -- [--seconds 1..3600]");
    Console.WriteLine("Reads all four XInput slots. Prints state changes only. Ctrl+C stops monitoring.");
    return 0;
}

int seconds = 30;
if (args.Length != 0 &&
    (args is not ["--seconds", _] || !int.TryParse(args[1], out seconds) || seconds is < 1 or > 3600))
{
    Console.Error.WriteLine("Expected --seconds followed by a number from 1 to 3600.");
    return 2;
}
if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("XInput monitoring requires Windows.");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
string?[] previous = new string?[4];
var elapsed = Stopwatch.StartNew();
Console.WriteLine($"Reading XInput slots for {seconds} seconds. No input is injected.");
try
{
    while (elapsed.Elapsed < TimeSpan.FromSeconds(seconds))
    {
        for (uint slot = 0; slot < 4; slot++)
        {
            uint result = NativeXInput.GetState(slot, out var state);
            var pad = state.Gamepad;
            string value = result switch
            {
                0 => $"Buttons=0x{pad.Buttons:X4} LT={pad.LeftTrigger} RT={pad.RightTrigger} LS=({pad.LeftX},{pad.LeftY}) RS=({pad.RightX},{pad.RightY})",
                1167 => "Disconnected",
                _ => $"XInput error {result}"
            };
            if (previous[slot] != value)
            {
                Console.WriteLine($"{DateTimeOffset.UtcNow:O} XInput[{slot}] {value}");
                previous[slot] = value;
            }
        }
        await Task.Delay(50, stop.Token);
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
return 0;

internal static partial class NativeXInput
{
    [LibraryImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    internal static partial uint GetState(uint userIndex, out XInputState state);
}

[StructLayout(LayoutKind.Sequential)]
internal struct XInputState
{
    public uint PacketNumber;
    public XInputGamepad Gamepad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct XInputGamepad
{
    public ushort Buttons;
    public byte LeftTrigger;
    public byte RightTrigger;
    public short LeftX;
    public short LeftY;
    public short RightX;
    public short RightY;
}
