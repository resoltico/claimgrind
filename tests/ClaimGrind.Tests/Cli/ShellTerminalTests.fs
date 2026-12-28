module ClaimGrind.Tests.ShellTerminalTests

open System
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
            testTask "every read ends after the console stopped giving keys" {
                do! endsEveryRead ()
            }
        ]
