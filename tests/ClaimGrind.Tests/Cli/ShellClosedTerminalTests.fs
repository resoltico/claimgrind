module ClaimGrind.Tests.ShellClosedTerminalTests

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading.Tasks
open Expecto
open ClaimGrind.Cli
open ClaimGrind.TestSupport

let private until what (condition: unit -> bool) =
    task {
        let timer = Stopwatch.StartNew()

        while not (condition ()) do
            if timer.Elapsed > TimeSpan.FromSeconds 20. then
                failtest $"Not within 20 seconds: {what}"

            do! Task.Delay 20
    }

/// `script` owns the terminal, so killing it alone closes the terminal under the shell.
let private onTerminal directory (command: string) =
    let start =
        ProcessStartInfo(
            "script",
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    let arguments =
        if OperatingSystem.IsLinux() then
            [ "-q"; "-c"; command; "/dev/null" ]
        else
            [ "-q"; "/dev/null"; "/bin/sh"; "-c"; command ]

    arguments |> List.iter start.ArgumentList.Add
    CliProcessEnvironment.clearInherited start
    CliProcessEnvironment.isolateProfile start directory

    for name, value in
        [
            "CLAIMGRIND_SERVICE_URL", "https://claims.example.test/"
            "CLAIMGRIND_OIDC_ISSUER", "https://identity.example.test/realm"
            "CLAIMGRIND_OIDC_CLIENT_ID", "synthetic-cli"
            "CLAIMGRIND_CLI_AUTH_MODE", "interactive"
            "SHELL", "/bin/sh"
            "TERM", "xterm"
        ] do
        start.Environment[name] <- value

    start

let private isRunning (id: int) =
    try
        use found = Process.GetProcessById id
        not found.HasExited
    with :? ArgumentException ->
        false

/// Closes the terminal under a shell that has text on its line, and waits until the shell is gone.
let private closeWithText hangUpReaches =
    task {
        let directory = Directory.CreateTempSubdirectory "claimgrind-closed-terminal-"
        let path name = Path.Combine(directory.FullName, name)
        let mutable shell = None

        try
            File.WriteAllText(
                path "shell.sh",
                "echo $$ > shell.pid\nexec dotnet '"
                + typeof<RemoteConfiguration>.Assembly.Location
                + "' shell\n"
            )

            // The parent that ignores the hang-up passes that on and stays to record the exit code.
            let command =
                if hangUpReaches then
                    "exec /bin/sh shell.sh"
                else
                    "trap '' HUP; /bin/sh shell.sh; echo $? > shell.exit"

            use terminal =
                new OwnedServiceProcess(onTerminal directory.FullName command, 65536, 65536)

            let shows (text: string) () =
                Encoding.UTF8
                    .GetString(terminal.Output.Bytes)
                    .Contains(text, StringComparison.Ordinal)

            do! until "the prompt" (shows "claimgrind> ")
            let id = int (File.ReadAllText(path "shell.pid"))
            shell <- Some id
            do! terminal.StandardInput.WriteAsync "help abc"
            do! terminal.StandardInput.FlushAsync()
            do! until "the typed text" (shows "help abc")

            use script = Process.GetProcessById terminal.Id
            script.Kill()
            do! until "the end of the shell" (fun () -> not (isRunning id))

            if hangUpReaches then
                return None
            else
                let recorded = path "shell.exit"

                do!
                    until "the exit code" (fun () ->
                        File.Exists recorded && FileInfo(recorded).Length > 1L)

                return Some((File.ReadAllText recorded).Trim())
        finally
            // The shell outlives its terminal when the test fails.
            shell
            |> Option.iter (fun id ->
                try
                    use left = Process.GetProcessById id
                    left.Kill()
                    left.WaitForExit 5000 |> ignore
                with
                | :? ArgumentException
                | :? InvalidOperationException -> ())

            directory.Delete true
    }

[<Tests>]
let tests =
    testList
        "shell on a closed terminal"
        [
            testTask "text on the line does not keep the shell running without a hang-up signal" {
                let! exitCode = closeWithText false
                Expect.equal exitCode (Some "0") "The exit code of the end of input"
            }
            testTask "the hang-up signal ends the shell" {
                let! _ = closeWithText true
                ()
            }
        ]
