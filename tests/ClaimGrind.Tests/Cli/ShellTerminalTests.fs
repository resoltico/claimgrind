module ClaimGrind.Tests.ShellTerminalTests

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Text
open Expecto
open ClaimGrind.Cli

let private endsEveryRead () =
    task {
        use terminal =
            new ShellTerminal(
                ignore,
                10,
                (fun () -> raise (InvalidOperationException "No console"))
            )

        // The first may be a question in the middle of a command; the prompt follows it.
        for prompt in [ "question"; "prompt" ] do
            let! line = terminal.Read(false, prompt).WaitAsync(TimeSpan.FromSeconds 5.)
            Expect.equal line ShellLine.End $"The {prompt} ends"
    }

/// Text and then the end-of-input keys that Unix gives for a closed terminal, Ctrl-Space or Ctrl-D.
let private endKeysAfterText () =
    task {
        for name, character, virtualKey in
            [
                "read-zero key", '\u0000', ConsoleKey.D2
                "EOF character", '\u0004', enum<ConsoleKey> 0
            ] do
            for closed in [ true; false ] do
                for question in [ true; false ] do
                    let keys =
                        [
                            for letter in "yes" ->
                                ConsoleKeyInfo(letter, enum<ConsoleKey> 0, false, false, false)
                        ]
                        @ [
                            ConsoleKeyInfo(character, virtualKey, false, false, true)
                            ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)
                        ]
                        |> Queue

                    use terminal =
                        new ShellTerminal(
                            ignore,
                            10,
                            keys.Dequeue,
                            (fun () -> 80),
                            (fun () -> closed)
                        )

                    let read () =
                        if question then
                            terminal.ReadAnswer "Continue? "
                        else
                            terminal.Read(true, "> ")

                    let! line = read().WaitAsync(TimeSpan.FromSeconds 5.)
                    let case = $"{name}, terminal closed: {closed}, question: {question}"

                    if not closed then
                        Expect.equal line (ShellLine.Text "yes") $"{case}: the line is kept"
                    else
                        Expect.equal line ShellLine.End $"{case}: nothing on the line is used"
                        let! next = terminal.Read(true, "> ").WaitAsync(TimeSpan.FromSeconds 5.)
                        Expect.equal next ShellLine.End $"{case}: the next prompt ends too"
    }

/// A terminal that wraps like the common ones: a full row wraps only when the next character comes,
/// a wide character that does not fit starts the next row, and a resize wraps the text again or, as in
/// xterm, leaves every row as it is and cuts what does not fit.
type private Screen(initial: int, rewraps: bool) =
    let mutable columns = initial
    // Each row holds the text of its cells; a wide character is followed by an empty cell.
    let rows = List<List<string>>([ List<string>() ])
    let wrapped = HashSet<int>()
    let mutable row = 0
    let mutable column = 0

    let cells (rune: Rune) =
        let value = rune.Value

        if value = 0x0301 then
            0
        elif value >= 0x1100 && (value <= 0x115F || (value >= 0x2E80 && value <= 0xD7A3)) then
            2
        else
            1

    let place (text: string) width =
        if column + width > columns then
            wrapped.Add row |> ignore
            row <- row + 1
            column <- 0

        while rows.Count <= row do
            rows.Add(List<string>())

        let line = rows[row]

        while line.Count < column + width do
            line.Add " "

        line[column] <- text

        if width = 2 then
            line[column + 1] <- ""

        column <- column + width

    let put (rune: Rune) =
        match cells rune with
        | 0 -> rows[row][column - 1] <- rows[row][column - 1] + rune.ToString()
        | width -> place (rune.ToString()) width

    member _.Columns = columns

    member _.Write(text: string) =
        let mutable index = 0

        while index < text.Length do
            if text[index] = '\u001b' then
                let finish = text.IndexOfAny([| 'A'; 'J'; 'K' |], index)
                let argument = text.Substring(index + 2, finish - index - 2)

                match text[finish], argument with
                | 'A', count -> row <- max 0 (row - int count)
                | 'J', "" ->
                    rows.RemoveRange(row + 1, rows.Count - row - 1)

                    rows[row]
                        .RemoveRange(min column rows[row].Count, max 0 (rows[row].Count - column))

                    wrapped.RemoveWhere(fun number -> number >= row) |> ignore
                | 'K', "2" -> rows[row].Clear()
                | _ -> failtest $"The screen does not know {text.Substring(index + 1)}"

                index <- finish + 1
            else
                let rune = Rune.GetRuneAt(text, index)

                match rune.Value with
                | 13 -> column <- 0
                | 10 ->
                    row <- row + 1
                    column <- 0

                    while rows.Count <= row do
                        rows.Add(List<string>())
                | _ -> put rune

                index <- index + rune.Utf16SequenceLength

    member this.Resize next =
        if rewraps then
            let lines: string list = this.Lines
            columns <- next
            rows.Clear()
            rows.Add(List<string>())
            wrapped.Clear()
            row <- 0
            column <- 0
            this.Write(lines |> String.concat "\n")
        else
            columns <- next
            column <- min column next

            for line in rows do
                line.RemoveRange(min next line.Count, max 0 (line.Count - next))

    /// The text without the breaks that the width made.
    member _.Lines: string list =
        let text = StringBuilder()

        for number in 0 .. rows.Count - 1 do
            text.Append(String.Concat rows[number]) |> ignore

            if number < rows.Count - 1 && not (wrapped.Contains number) then
                text.Append '\n' |> ignore

        text.ToString().Split '\n' |> Array.toList

let private typed (text: string) =
    [
        for character in text ->
            let key =
                if character = '\t' then
                    ConsoleKey.Tab
                else
                    enum<ConsoleKey> 0

            ConsoleKeyInfo(character, key, false, false, false)
    ]

let private named key =
    ConsoleKeyInfo('\000', key, false, false, false)

let private backspace = named ConsoleKey.Backspace
let private enter = named ConsoleKey.Enter

[<RequireQualifiedAccess; NoEquality; NoComparison>]
type private Step =
    | Keys of ConsoleKeyInfo list
    | Resize of int

/// What the screen shows below earlier output once the steps have been typed.
let private shownOn rewraps columns prompt lines =
    task {
        let screen = Screen(columns, rewraps)
        screen.Write "earlier output\n"
        use steps = new BlockingCollection<Step>()
        let keys = Queue<ConsoleKeyInfo>()

        let readKey () =
            while keys.Count = 0 do
                match steps.Take() with
                | Step.Keys next -> next |> List.iter keys.Enqueue
                | Step.Resize next -> screen.Resize next

            keys.Dequeue()

        use terminal =
            new ShellTerminal(screen.Write, 1000, readKey, (fun () -> screen.Columns))

        let answers = List<ShellLine>()

        for line in lines do
            let reading = terminal.Read(true, prompt)

            for step in line @ [ Step.Keys [ enter ] ] do
                steps.Add step

            let! answer = reading.WaitAsync(TimeSpan.FromSeconds 5.)
            answers.Add answer

        return List.ofSeq answers, screen.Lines
    }

let private shown = shownOn true

let private showsOnce () =
    task {
        for name, prompt, text, removed in
            [
                "longer than a row", "> ", String('a', 45), 3
                "back to one row", "> ", String('a', 21), 5
                "ends at the last column", "> ", String('a', 19), 1
                "one past the last column", "> ", String('a', 20), 1
                "wide characters", "> ", "事故受付" + String('番', 20), 3
                "a wide character that does not fit", "> a", String('番', 12), 2
                "a combining mark at the last column", "> ", String('a', 17) + "e\u0301bcd", 2
                "a prompt longer than a row",
                "Type CC-5NRH-CGNQ-4TR4-80B2-30 to confirm: ",
                "abc",
                2
                "escaped data", "> ", String('a', 14) + "\t\\\tb", 3
            ] do
            let! answers, screen =
                shown 20 prompt [ [ Step.Keys(typed text @ List.replicate removed backspace) ] ]

            let kept = text.Substring(0, text.Length - removed)
            Expect.equal answers [ ShellLine.Text kept ] $"{name}: the line that was read"

            Expect.equal
                screen
                [ "earlier output"; prompt + TerminalText.data kept; "" ]
                $"{name}: the screen shows the line once"
    }

let private keepsTheQuestion () =
    task {
        let screen = Screen(20, true)
        let question = "Type CC-5NRH-CGNQ-4TR4-80B2-30 to confirm: "
        screen.Write question
        let keys = Queue<ConsoleKeyInfo>(typed "CCX" @ [ backspace; enter ])

        use terminal =
            new ShellTerminal(screen.Write, 1000, keys.Dequeue, (fun () -> screen.Columns))

        let! answer = terminal.ReadAnswer(question).WaitAsync(TimeSpan.FromSeconds 5.)
        Expect.equal answer (ShellLine.Text "CC") "The answer"
        Expect.equal screen.Lines [ question + "CC"; "" ] "Backspace leaves the question"
    }

let private recallsOnce () =
    task {
        let long = String('b', 50)

        let! _, screen =
            shown
                20
                "> "
                [
                    [ Step.Keys(typed long) ]
                    [
                        Step.Keys(
                            typed (String('c', 30))
                            @ [
                                named ConsoleKey.UpArrow
                                named ConsoleKey.DownArrow
                                named ConsoleKey.UpArrow
                            ]
                        )
                    ]
                ]

        Expect.equal
            screen
            [ "earlier output"; "> " + long; "> " + long; "" ]
            "The recalled line replaces the typed one"
    }

let private resizesWhileTyping () =
    task {
        for rewraps, before, after in
            [
                for rewraps in [ true; false ] do
                    for before, after in [ 20, 13; 13, 20; 20, 60; 60, 20 ] do
                        rewraps, before, after
            ] do
            let! _, screen =
                shownOn
                    rewraps
                    before
                    "> "
                    [
                        [
                            Step.Keys(typed (String('a', 45)))
                            Step.Resize after
                            Step.Keys([ backspace; backspace ] @ typed "bc")
                        ]
                    ]

            // A wider window can take a row of earlier output with it, never leave an old line.
            Expect.equal
                (screen |> List.filter (fun line -> line.StartsWith '>'))
                [ "> " + String('a', 43) + "bc" ]
                $"From {before} to {after} columns, wrapped again: {rewraps}, the line appears once"

            if rewraps && after < before then
                Expect.equal screen[0] "earlier output" "A narrower window keeps earlier output"
    }

[<Tests>]
let tests =
    testList
        "shell terminal keys"
        [
            testCase "Unix EOF needs no virtual key or Control metadata" (fun () ->
                let eof = ConsoleKeyInfo('\u0004', enum<ConsoleKey> 0, false, false, false)

                Expect.isTrue
                    (ShellKeys.isEndOfInput true true eof)
                    "Unix ReadKey may return only its configured EOF character")
            testCase "EOF terminates only an empty prompt" (fun () ->
                let unix = ConsoleKeyInfo('\u0004', enum<ConsoleKey> 0, false, false, false)
                let control = ConsoleKeyInfo('\u0004', ConsoleKey.D, false, false, true)
                let ordinary = ConsoleKeyInfo('d', ConsoleKey.D, false, false, false)

                Expect.isTrue
                    (ShellKeys.isEndOfInput false true control)
                    "Control-D remains supported"

                Expect.isFalse
                    (ShellKeys.isEndOfInput true false unix)
                    "A Unix EOF cannot discard a draft"

                Expect.isFalse
                    (ShellKeys.isEndOfInput true false control)
                    "Control-D cannot discard a draft"

                Expect.isFalse (ShellKeys.isEndOfInput true true ordinary) "An ordinary D is text")
            testCase
                "Unix read-zero sentinel cannot terminate Windows or a nonempty draft"
                (fun () ->
                    let eof = ConsoleKeyInfo('\u0000', ConsoleKey.D2, false, false, true)

                    Expect.isTrue
                        (ShellKeys.isEndOfInput true true eof)
                        "Observed Linux read-zero key is EOF"

                    Expect.isFalse
                        (ShellKeys.isEndOfInput false true eof)
                        "Windows Control-2 remains input"

                    Expect.isFalse
                        (ShellKeys.isEndOfInput true false eof)
                        "EOF cannot discard draft text")
            testTask "an edited line shows once, however many rows it takes" { do! showsOnce () }
            testTask "an edited answer keeps its question" { do! keepsTheQuestion () }
            testTask "a recalled line replaces a longer one" { do! recallsOnce () }
            testTask "a resize while typing leaves no old line" { do! resizesWhileTyping () }
            testTask "an end-of-input key after text ends the shell only when the terminal closed" {
                do! endKeysAfterText ()
            }
            testTask "every read ends after the console stopped giving keys" {
                do! endsEveryRead ()
            }
        ]
