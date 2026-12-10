#r "nuget: Spectre.Console, 0.49.1"

// Real-time Spectre.Console F# TUI for EtherBus live XInput[0..1] monitoring + on-demand UDP 3245 pktmon PCAP capture.
// Keys: [S] Start/Stop UDP 3245 PCAP capture | [C] Clear event log | [Q] Quit cleanly

open System
open System.Diagnostics
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Spectre.Console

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

    let tryRead (idx: uint32) =
        let mutable st = Unchecked.defaultof<XInputState>
        if XInputGetState(idx, &st) = 0u then Some st.Gamepad else None

let decodeButtons (b: uint16) =
    let flags =
        [ 0x1000us, "A"; 0x2000us, "B"; 0x4000us, "X"; 0x8000us, "Y"
          0x0100us, "LB"; 0x0200us, "RB"; 0x0020us, "Back"; 0x0010us, "Start"
          0x0040us, "L3"; 0x0080us, "R3"
          0x0001us, "Up"; 0x0002us, "Down"; 0x0004us, "Left"; 0x0008us, "Right" ]
    let active = flags |> List.choose (fun (mask, name) -> if (b &&& mask) <> 0us then Some name else None)
    if active.IsEmpty then "-" else String.Join(" ", active)

let runPktMon (args: string) =
    let psi = ProcessStartInfo("pktmon.exe", args)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.CreateNoWindow <- true
    use p = Process.Start(psi)
    p.WaitForExit(10000) |> ignore

let capturesDir = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", ".tools", "captures"))
Directory.CreateDirectory(capturesDir) |> ignore
let isoStamp () = DateTime.Now.ToString("yyyy-MM-ddTHH-mm-ss")
let sessionStamp = isoStamp ()
let logPath = Path.Combine(capturesDir, sprintf "%s_xinput-events.log" sessionStamp)
File.WriteAllText(logPath, sprintf "[%s] Started EtherBus Spectre.Console Live Monitor\n" (DateTime.Now.ToString("HH:mm:ss")))

let mutable capturing = false
let mutable captureStart = DateTime.MinValue
let mutable currentEtlPath = ""
let mutable currentPcapPath = ""
let mutable statusNote = "Press [S] to start UDP 3245 PCAP capture, [C] to clear log, [Q] to quit."
let mutable recentEvents: string list = []
let mutable prevSig = [| ""; "" |]
let mutable changeCount = [| 0; 0 |]

let addEvent (line: string) =
    let stamped = sprintf "[%s] %s" (DateTime.Now.ToString("HH:mm:ss.fff")) line
    File.AppendAllText(logPath, stamped + Environment.NewLine)
    recentEvents <- (stamped :: recentEvents) |> List.truncate 10

let startCapture () =
    try
        let stamp = isoStamp ()
        currentEtlPath <- Path.Combine(capturesDir, sprintf "%s_udp3245-gamepad.etl" stamp)
        currentPcapPath <- Path.Combine(capturesDir, sprintf "%s_udp3245-gamepad.pcapng" stamp)
        runPktMon "stop"
        runPktMon "filter remove"
        runPktMon "filter add EtherBusUDP3245 -t UDP -p 3245"
        runPktMon (sprintf "start --capture --pkt-size 128 --file-name \"%s\"" currentEtlPath)
        capturing <- true
        captureStart <- DateTime.Now
        statusNote <- sprintf "Capturing UDP 3245 -> %s (press [S] to stop)" (Path.GetFileName(currentPcapPath))
        addEvent (sprintf "PCAP capture STARTED -> %s" (Path.GetFileName(currentPcapPath)))
    with ex ->
        statusNote <- sprintf "Failed to start pktmon (run elevated): %s" ex.Message

let stopCapture () =
    if capturing then
        try
            runPktMon "stop"
            runPktMon "filter remove"
            runPktMon (sprintf "etl2pcap \"%s\" --out \"%s\"" currentEtlPath currentPcapPath)
            if File.Exists(currentEtlPath) then File.Delete(currentEtlPath)
            capturing <- false
            let kb = if File.Exists(currentPcapPath) then float (FileInfo(currentPcapPath).Length) / 1024.0 else 0.0
            statusNote <- sprintf "Saved %.1f KB -> .tools\\captures\\%s" kb (Path.GetFileName(currentPcapPath))
            addEvent (sprintf "PCAP capture STOPPED (%.1f KB) -> %s" kb (Path.GetFileName(currentPcapPath)))
        with ex ->
            capturing <- false
            statusNote <- sprintf "Error stopping pktmon: %s" ex.Message

let buildView () =
    let root = Table().Border(TableBorder.Rounded).Expand()
    root.AddColumn(TableColumn("[bold cyan]EtherBus Live Monitor[/]   [black on yellow] [[S]] Start/Stop PCAP [/]  [black on cyan] [[C]] Clear Log [/]  [white on red] [[Q]] Quit [/]")) |> ignore

    // 1. Capture status bar
    let capMarkup =
        if capturing then
            let dur = DateTime.Now - captureStart
            sprintf "[bold red]● RECORDING UDP 3245[/]  (%02d:%02d)  |  %s" (int dur.TotalMinutes) dur.Seconds (Markup.Escape(statusNote))
        else
            sprintf "[grey]○ PCAP IDLE[/]  |  %s" (Markup.Escape(statusNote))
    root.AddRow(Markup(capMarkup)) |> ignore

    // 2. XInput table (Player 1 & Player 2)
    let gpTable = Table().Border(TableBorder.Simple).Expand()
    gpTable.AddColumn("Slot") |> ignore
    gpTable.AddColumn("Status") |> ignore
    gpTable.AddColumn("Buttons") |> ignore
    gpTable.AddColumn("Triggers") |> ignore
    gpTable.AddColumn("Left Stick") |> ignore
    gpTable.AddColumn("Right Stick") |> ignore
    gpTable.AddColumn("Events") |> ignore

    for i in 0 .. 1 do
        match NativeXInput.tryRead (uint32 i) with
        | None ->
            gpTable.AddRow(sprintf "P%d (XInput %d)" (i + 1) i, "[grey]OFFLINE[/]", "-", "-", "-", "-", string changeCount.[i]) |> ignore
        | Some g ->
            let btns = decodeButtons g.Buttons
            let sigStr = sprintf "Btn=%s LT=%d RT=%d LS=(%d,%d) RS=(%d,%d)" btns (int g.LeftTrigger / 32 * 32) (int g.RightTrigger / 32 * 32) (int g.ThumbLX / 4096 * 4096) (int g.ThumbLY / 4096 * 4096) (int g.ThumbRX / 4096 * 4096) (int g.ThumbRY / 4096 * 4096)
            if sigStr <> prevSig.[i] then
                if prevSig.[i] <> "" then
                    changeCount.[i] <- changeCount.[i] + 1
                    addEvent (sprintf "P%d: %s" (i + 1) sigStr)
                prevSig.[i] <- sigStr
            let activeStyle = if g.Buttons <> 0us || g.LeftTrigger > 10uy || g.RightTrigger > 10uy || abs (int g.ThumbLX) > 4000 || abs (int g.ThumbLY) > 4000 then "[bold green]ACTIVE[/]" else "[cyan]READY[/]"
            gpTable.AddRow(
                sprintf "[bold]P%d[/] (XInput %d)" (i + 1) i,
                activeStyle,
                Markup.Escape(btns),
                sprintf "LT:%3d RT:%3d" g.LeftTrigger g.RightTrigger,
                sprintf "(%6d, %6d)" g.ThumbLX g.ThumbLY,
                sprintf "(%6d, %6d)" g.ThumbRX g.ThumbRY,
                string changeCount.[i]
            ) |> ignore
    root.AddRow(gpTable) |> ignore

    // 3. Recent Event Log
    let logLines =
        if recentEvents.IsEmpty then "[grey](Waiting for stick/button movement...)[/]"
        else recentEvents |> List.rev |> List.map Markup.Escape |> String.concat "\n"
    root.AddRow(Panel(Markup(logLines)).Header(sprintf "Recent Input & Capture Events (.tools\\captures\\%s)" (Path.GetFileName(logPath))).Expand()) |> ignore
    root

Console.Clear()
let mutable running = true
try
    AnsiConsole.Live(buildView()).AutoClear(false).Start(fun ctx ->
        ctx.Refresh()
        while running do
            while Console.KeyAvailable do
                let k = Console.ReadKey(true).Key
                match k with
                | ConsoleKey.S -> if capturing then stopCapture () else startCapture ()
                | ConsoleKey.C -> recentEvents <- []; changeCount.[0] <- 0; changeCount.[1] <- 0
                | ConsoleKey.Q | ConsoleKey.Escape -> running <- false
                | _ -> ()
            ctx.UpdateTarget(buildView())
            ctx.Refresh()
            Thread.Sleep(50)
    )
finally
    if capturing then stopCapture ()
    printfn "\nEtherBus Live Monitor exited cleanly."
