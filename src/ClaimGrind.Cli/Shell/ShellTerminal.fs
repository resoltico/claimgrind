namespace ClaimGrind.Cli

open System
open System.Runtime.InteropServices
open System.Text
open System.Threading
open System.Threading.Tasks

[<RequireQualifiedAccess>]
type internal ShellLine =
    | Text of string
    | Interrupted of hadText: bool
    | End

module internal ShellKeys =
    let isEndOfInput isUnix isEmpty (key: ConsoleKeyInfo) =
        let control =
            (key.Modifiers &&& ConsoleModifiers.Control) <> enum<ConsoleModifiers> 0

        isEmpty
        && (key.KeyChar = '\u0004'
            || (key.Key = ConsoleKey.D && control)
            || (isUnix && key.Key = ConsoleKey.D2 && key.KeyChar = '\u0000' && control))

module internal ShellInput =
    [<Struct; StructLayout(LayoutKind.Sequential)>]
    type private PollRequest =
        {
            Descriptor: int
            Events: int16
            mutable Returned: int16
        }

    [<Literal>]
    let private Readable = 0x1s

    [<Literal>]
    let private HangUp = 0x10s

    [<DllImport("libc", EntryPoint = "poll")>]
    extern int private poll(PollRequest& request, unativeint count, int timeout)

    /// Whether the terminal behind standard input has closed. On macOS `isatty` still says yes then,
    /// and `poll` reports the hang-up only when it is also asked for input.
    let isClosed () =
        if OperatingSystem.IsWindows() then
            false
        else
            let mutable request =
                {
                    Descriptor = 0
                    Events = Readable
                    Returned = 0s
                }

            poll (&request, 1un, 0) = 1 && request.Returned &&& HangUp <> 0s

/// How far a terminal wraps an edited line.
module internal ShellLineRows =
    /// The row of the cursor after `text`, counted from the row where it began. A full row wraps only
    /// when the next character comes. Every code point counts alone, so a terminal that joins some of
    /// them, as in an emoji, uses no more rows than this.
    let cursor columns (text: string) =
        let mutable row = 0
        let mutable column = 0

        for rune in text.EnumerateRunes() do
            if rune.Value = int '\n' then
                row <- row + 1
                column <- 0
            else
                let cells = max 0 (Wcwidth.UnicodeCalculator.GetWidth(rune.ToString()))

                if column + cells > columns then
                    row <- row + 1
                    column <- cells
                else
                    column <- column + cells

        row

    /// The console tells no width when the output is not a terminal; nothing wraps there.
    let consoleColumns () =
        try
            let width = Console.WindowWidth
            if width > 0 then width else Int32.MaxValue
        with :? IO.IOException ->
            Int32.MaxValue

/// One input worker owns ReadKey throughout the shell, including a cancelled or idle prompt.
type internal ShellTerminal
    (
        write: string -> unit,
        maximumCharacters: int,
        ?readKey: unit -> ConsoleKeyInfo,
        ?columns: unit -> int,
        ?terminalClosed: unit -> bool
    ) =
    let readKey = defaultArg readKey (fun () -> Console.ReadKey true)
    let columns = defaultArg columns ShellLineRows.consoleColumns
    let terminalClosed = defaultArg terminalClosed ShellInput.isClosed
    let gate = obj ()
    let requested = new SemaphoreSlim(0, 1)
    let history = ResizeArray<string>()
    let buffer = StringBuilder()
    let mutable pending: TaskCompletionSource<ShellLine> option = None
    let mutable remember = false
    let mutable position = 0
    let mutable draft = ""
    let mutable activePrompt = ""
    /// The prompt and the escaped line as they are on the screen, and the width they were written at.
    let shown = StringBuilder()
    let mutable shownColumns = 0
    let mutable disposed = false
    /// The console gives no more keys, so nothing would complete a later read.
    let mutable ended = false

    let show (text: string) =
        shown.Append text |> ignore
        shownColumns <- columns ()
        text

    /// Not every terminal wraps its text again after a resize. The larger count then leaves no old line,
    /// but it can take rows of earlier output with it.
    let redraw () =
        let text = shown.ToString()

        let rows =
            max (ShellLineRows.cursor shownColumns text) (ShellLineRows.cursor (columns ()) text)

        shown.Clear() |> ignore

        write (
            (if rows > 0 then $"\u001b[{rows}A" else "")
            + "\r\u001b[J"
            + show (activePrompt + TerminalText.data (buffer.ToString()))
        )

    let complete value =
        let receiver = pending
        pending <- None
        receiver |> Option.iter (fun target -> target.TrySetResult value |> ignore)

    let recall delta =
        if position = history.Count then
            draft <- buffer.ToString()

        position <- Math.Clamp(position + delta, 0, history.Count)
        buffer.Clear() |> ignore

        buffer.Append(
            if position = history.Count then
                draft
            else
                history[position]
        )
        |> ignore

        redraw ()

    let accepted () =
        let line = buffer.ToString()

        if remember && not (String.IsNullOrWhiteSpace line) then
            if history.Count = 0 || history[history.Count - 1] <> line then
                history.Add line

            if history.Count > 100 then
                history.RemoveAt 0

        buffer.Clear() |> ignore
        write "\n"
        complete (ShellLine.Text line)

    let erase () =
        if buffer.Length > 0 then
            let last = buffer[buffer.Length - 1]
            buffer.Length <- buffer.Length - 1

            if Char.IsLowSurrogate last && buffer.Length > 0 then
                buffer.Length <- buffer.Length - 1

            redraw ()

    let append character =
        if buffer.Length < maximumCharacters then
            buffer.Append(character: char) |> ignore

            if Char.IsHighSurrogate character then
                ()
            elif
                Char.IsLowSurrogate character
                && buffer.Length > 1
                && Char.IsHighSurrogate buffer[buffer.Length - 2]
            then
                write (show (TerminalText.data (buffer.ToString(buffer.Length - 2, 2))))
            else
                write (show (TerminalText.data (string character)))

    let isEndOfInput isEmpty key =
        ShellKeys.isEndOfInput (not (OperatingSystem.IsWindows())) isEmpty key

    let key (key: ConsoleKeyInfo) =
        match key.Key with
        | ConsoleKey.Enter -> accepted ()
        | ConsoleKey.Backspace -> erase ()
        | ConsoleKey.Tab -> append '\t'
        | ConsoleKey.UpArrow when remember -> recall -1
        | ConsoleKey.DownArrow when remember -> recall 1
        | _ when isEndOfInput (buffer.Length = 0) key ->
            write "\n"
            complete ShellLine.End
        // A closed terminal gives the end-of-input key again and again; a person pressing it keeps the line.
        | _ when isEndOfInput true key && terminalClosed () ->
            buffer.Clear() |> ignore
            ended <- true
            complete ShellLine.End
        | _ when not (Char.IsControl key.KeyChar) -> append key.KeyChar
        | _ -> ()

    let active () =
        lock gate (fun () -> not disposed && pending.IsSome)

    let worker () =
        try
            while not disposed do
                requested.Wait()

                while active () do
                    let received = readKey ()

                    lock gate (fun () ->
                        if pending.IsSome then
                            key received)
        with
        | :? InvalidOperationException
        | :? IO.IOException ->
            lock gate (fun () ->
                ended <- true
                complete ShellLine.End)

    do Task.Run(Action worker) |> ignore

    let read keepHistory prompt isShown =
        lock gate (fun () ->
            if pending.IsSome then
                invalidOp "Only one shell input read may be active."

            let completion =
                TaskCompletionSource<ShellLine>(TaskCreationOptions.RunContinuationsAsynchronously)

            pending <- Some completion
            remember <- keepHistory
            position <- history.Count
            draft <- ""
            buffer.Clear() |> ignore
            activePrompt <- prompt
            shown.Clear() |> ignore

            let prompt = show prompt

            if prompt.Length > 0 && not isShown then
                write prompt

            if ended then
                complete ShellLine.End
            elif requested.CurrentCount = 0 then
                requested.Release() |> ignore

            completion.Task)

    member _.Read(keepHistory, prompt) = read keepHistory prompt false

    /// The question is on the screen already, and an edited answer writes it again.
    member _.ReadAnswer question = read false question true

    member _.CancelRead() =
        lock gate (fun () ->
            let hadText = buffer.Length > 0
            buffer.Clear() |> ignore
            complete (ShellLine.Interrupted hadText))

    member _.Interrupt() =
        lock gate (fun () ->
            let hadText = buffer.Length > 0
            buffer.Clear() |> ignore

            try
                write "\n"
            with
            | :? IO.IOException
            | :? ObjectDisposedException -> ()

            complete (ShellLine.Interrupted hadText))

    interface IDisposable with
        member _.Dispose() =
            lock gate (fun () ->
                disposed <- true
                complete ShellLine.End
                history.Clear()
                buffer.Clear() |> ignore

                if requested.CurrentCount = 0 then
                    requested.Release() |> ignore)
