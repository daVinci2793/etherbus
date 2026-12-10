// Functional-first deterministic EtherBus Virtual Gamepad TUI verifier (F# / dotnet fsi)
// Sends signed 56-byte UDP 3245 frames to Slot 1 and compares SENT vs live Windows XInputGetState readback.

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Runtime.InteropServices
open System.Security.Cryptography
open System.Threading

[<Struct; StructLayout(LayoutKind.Sequential)>]
type XInputGamepad =
    val Buttons: uint16
    val LeftTrigger: byte
    val RightTrigger: byte
    val ThumbLX: int16
    val ThumbLY: int16
    val ThumbRX: int16
    val ThumbRY: int16

[<Struct; StructLayout(LayoutKind.Sequential)>]
type XInputState =
    val PacketNumber: uint32
    val Gamepad: XInputGamepad

module NativeXInput =
    [<DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")>]
    extern uint32 XInputGetState(uint32 dwUserIndex, XInputState& pState)

    let tryRead (userIndex: uint32) =
        let mutable st = Unchecked.defaultof<XInputState>
        if XInputGetState(userIndex, &st) = 0u then Some st.Gamepad else None

type InputSample =
    { Name: string
      Buttons: uint32
      LT: byte
      RT: byte
      LX: int16
      LY: int16
      RX: int16
      RY: int16 }

let neutral name =
    { Name = name; Buttons = 0u; LT = 0uy; RT = 0uy; LX = 0s; LY = 0s; RX = 0s; RY = 0s }

let testSequence: InputSample list =
    [ neutral "NEUTRAL (Baseline)"
      { neutral "LEFT STICK -> RIGHT (+32767, 0)" with LX = 32767s }
      { neutral "LEFT STICK -> LEFT (-32767, 0)" with LX = -32767s }
      { neutral "LEFT STICK -> UP (0, +32767)" with LY = 32767s }
      { neutral "LEFT STICK -> DOWN (0, -32767)" with LY = -32767s }
      { neutral "RIGHT STICK -> RIGHT (+32767, 0)" with RX = 32767s }
      { neutral "RIGHT STICK -> UP (0, +32767)" with RY = 32767s }
      { neutral "LEFT TRIGGER (100%)" with LT = 255uy }
      { neutral "RIGHT TRIGGER (100%)" with RT = 255uy }
      { neutral "BUTTON A (0x0001)" with Buttons = 0x0001u }
      { neutral "BUTTON B (0x0002)" with Buttons = 0x0002u }
      { neutral "BUTTON X (0x0004)" with Buttons = 0x0004u }
      { neutral "BUTTON Y (0x0008)" with Buttons = 0x0008u }
      { neutral "LEFT BUMPER (0x0010)" with Buttons = 0x0010u }
      { neutral "RIGHT BUMPER (0x0020)" with Buttons = 0x0020u }
      { neutral "BACK (0x0040)" with Buttons = 0x0040u }
      { neutral "START (0x0080)" with Buttons = 0x0080u }
      { neutral "L3 / LEFT STICK CLICK (0x0200)" with Buttons = 0x0200u }
      { neutral "R3 / RIGHT STICK CLICK (0x0400)" with Buttons = 0x0400u }
      { neutral "D-PAD UP (0x1000)" with Buttons = 0x1000u }
      { neutral "D-PAD RIGHT (0x8000)" with Buttons = 0x8000u }
      { neutral "D-PAD DOWN (0x2000)" with Buttons = 0x2000u }
      { neutral "D-PAD LEFT (0x4000)" with Buttons = 0x4000u }
      neutral "NEUTRAL (Final)" ]

let encodeFrame (key: byte[]) (epoch: uint64) (seq: uint32) (msgType: byte) (slot: byte) (s: InputSample) =
    let buf = Array.zeroCreate<byte> 56
    buf.[0] <- 0x45uy; buf.[1] <- 0x42uy; buf.[2] <- 0x01uy; buf.[3] <- msgType; buf.[4] <- slot
    BitConverter.GetBytes(epoch).CopyTo(buf, 8)
    BitConverter.GetBytes(seq).CopyTo(buf, 16)
    BitConverter.GetBytes(s.Buttons).CopyTo(buf, 20)
    buf.[24] <- s.LT; buf.[25] <- s.RT
    BitConverter.GetBytes(s.LX).CopyTo(buf, 26)
    BitConverter.GetBytes(s.LY).CopyTo(buf, 28)
    BitConverter.GetBytes(s.RX).CopyTo(buf, 30)
    BitConverter.GetBytes(s.RY).CopyTo(buf, 32)
    use hmac = new HMACSHA256(key)
    let tag = hmac.ComputeHash(buf, 0, 40)
    Array.Copy(tag, 0, buf, 40, 16)
    buf

let resolveKeyPath () =
    [ Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "EtherBus", "gamepad.key")
      Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EtherBus", "gamepad.key") ]
    |> List.filter File.Exists
    |> List.sortByDescending (fun p -> File.GetLastWriteTimeUtc(p))
    |> List.tryHead

let formatXInput (gp: XInputGamepad option) =
    match gp with
    | None -> "XInput[0]: NOT CONNECTED"
    | Some g ->
        sprintf "XInput[0]: Btn=0x%04X  LT=%3d RT=%3d  LS=(%6d,%6d)  RS=(%6d,%6d)"
            g.Buttons g.LeftTrigger g.RightTrigger g.ThumbLX g.ThumbLY g.ThumbRX g.ThumbRY

match resolveKeyPath () with
| None ->
    eprintfn "ERROR: Could not find EtherBus gamepad.key."
    Environment.Exit(1)
| Some keyPath ->
    let key = File.ReadAllBytes(keyPath)
    use udp = new UdpClient()
    let ep = IPEndPoint(IPAddress.Loopback, 3245)
    let epoch = uint64 (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
    let mutable seq = 0u

    Console.Clear()
    printfn "=== EtherBus Deterministic Gamepad Input Verifier (F# / UDP 3245 -> XInput) ==="
    printfn "Have Eden (or joy.cpl) visible side-by-side."
    printf "Press ENTER when ready to start (24 discrete steps + smooth Left/Right stick sweeps)..."
    Console.ReadLine() |> ignore

    Console.CursorVisible <- false
    try
        printfn "\n%-34s | %-44s | %s" "STEP" "SENT (CANONICAL)" "LIVE OS READBACK (XInputGetState)"
        printfn "%s" (String('-', 140))

        for sample in testSequence do
            // Hold each step at ~30 Hz for 1.8 seconds (54 frames) so dead-man never trips
            for i in 1 .. 54 do
                seq <- seq + 1u
                let pkt = encodeFrame key epoch seq 0x01uy 1uy sample
                udp.Send(pkt, pkt.Length, ep) |> ignore
                Thread.Sleep(33)
                if i = 15 then
                    let sentStr =
                        sprintf "Btn=0x%04X LT=%3d RT=%3d LS=(%6d,%6d)"
                            sample.Buttons sample.LT sample.RT sample.LX sample.LY
                    let readStr = formatXInput (NativeXInput.tryRead 0u)
                    printfn "%-34s | %-44s | %s" sample.Name sentStr readStr

        // Smooth 60 Hz 360-degree Left Stick sweep (3 seconds)
        printfn "\n%-34s | Sweeping 0..360 deg @ 60 Hz (3s)..." "SMOOTH SWEEP: LEFT STICK"
        for i in 0 .. 180 do
            let rad = (float i / 90.0) * Math.PI
            let lx = int16 (Math.Round(Math.Cos(rad) * 32000.0))
            let ly = int16 (Math.Round(Math.Sin(rad) * 32000.0))
            seq <- seq + 1u
            let pkt = encodeFrame key epoch seq 0x01uy 1uy { neutral "LS_SWEEP" with LX = lx; LY = ly }
            udp.Send(pkt, pkt.Length, ep) |> ignore
            Thread.Sleep(16)

        // Smooth 60 Hz 360-degree Right Stick sweep (3 seconds)
        printfn "%-34s | Sweeping 0..360 deg @ 60 Hz (3s)..." "SMOOTH SWEEP: RIGHT STICK"
        for i in 0 .. 180 do
            let rad = (float i / 90.0) * Math.PI
            let rx = int16 (Math.Round(Math.Cos(rad) * 32000.0))
            let ry = int16 (Math.Round(Math.Sin(rad) * 32000.0))
            seq <- seq + 1u
            let pkt = encodeFrame key epoch seq 0x01uy 1uy { neutral "RS_SWEEP" with RX = rx; RY = ry }
            udp.Send(pkt, pkt.Length, ep) |> ignore
            Thread.Sleep(16)

        // Clean disconnect
        seq <- seq + 1u
        let disc = encodeFrame key epoch seq 0x03uy 1uy (neutral "DISCONNECT")
        udp.Send(disc, disc.Length, ep) |> ignore
        Thread.Sleep(50)
        printfn "%-34s | %-44s | %s" "POST-SWEEP NEUTRAL" "DISCONNECTED" (formatXInput (NativeXInput.tryRead 0u))
        printfn "\nDone! All %d discrete steps + both stick sweeps completed and Slot 1 neutralized." testSequence.Length
    finally
        Console.CursorVisible <- true
