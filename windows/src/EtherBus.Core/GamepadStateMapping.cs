namespace EtherBus.Core;

public static class GamepadStateMapping
{
    public static float NormalizeStick(short value, bool invert) =>
        Math.Clamp((invert ? 32767f - value : value + 32768f) / 65535f, 0f, 1f);

    public static uint HidButtons(uint buttons) =>
        (buttons & 0x00FFu)
        | ((buttons & 0x0200u) != 0 ? 256u : 0u)
        | ((buttons & 0x0400u) != 0 ? 512u : 0u)
        | ((buttons & 0x0100u) != 0 ? 1024u : 0u);

    public static int HatIndex(uint buttons) =>
        ((buttons & 0x1000u) != 0, (buttons & 0x8000u) != 0,
         (buttons & 0x2000u) != 0, (buttons & 0x4000u) != 0) switch
        {
            (true, false, false, false) => 1,
            (true, true, false, false) => 2,
            (false, true, false, false) => 3,
            (false, true, true, false) => 4,
            (false, false, true, false) => 5,
            (false, false, true, true) => 6,
            (false, false, false, true) => 7,
            (true, false, false, true) => 8,
            _ => 0
        };
}
