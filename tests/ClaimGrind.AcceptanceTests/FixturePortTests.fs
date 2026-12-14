module ClaimGrind.AcceptanceTests.FixturePortTests

open System
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open ClaimGrind.TestSupport
open Expecto

let private name =
    "fixture port reservations survive process boundaries and listener restart"

let private childMarker = "CLAIMGRIND_PORT_RESERVATION_PROBE"

let private probe port =
    let start =
        ProcessStartInfo(
            nonNull Environment.ProcessPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        )

    for argument in [ "--filter"; "FullyQualifiedName~" + name; "--minimum-expected-tests"; "1" ] do
        start.ArgumentList.Add argument

    let temporary =
        Directory.CreateDirectory(
            Path.Combine("/tmp", "cc-port-" + Guid.NewGuid().ToString("N")[..11]),
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )

    start.Environment["TMPDIR"] <- temporary.FullName
    start.Environment[childMarker] <- "1"
    start.Environment["CLAIMGRIND_ACCEPTANCE_PORT_RANGE"] <- $"{port}-{port}"

    try
        BoundedProcess.run start None 8192 15000
    finally
        temporary.Delete true

let private assertUnavailable port =
    let result = probe port

    let output =
        Encoding.UTF8.GetString result.StandardOutput
        + Encoding.UTF8.GetString result.StandardError

    Expect.notEqual result.ExitCode 0 "Another process cannot reserve this port"

    Expect.stringContains
        output
        $"No acceptance service port is available in {port}-{port}"
        "The child reached the allocator and reported exhaustion"

[<Tests>]
let tests =
    testCase name (fun () ->
        if Environment.GetEnvironmentVariable childMarker = "1" then
            use reservation = FixtureFiles.port ()
            Expect.notEqual reservation.Number 10080 "Chromium can navigate to the origin"
        else
            let port =
                use reservation = FixtureFiles.port ()
                let port = reservation.Number
                assertUnavailable port

                for _ in 1..2 do
                    use listener = new TcpListener(IPAddress.Loopback, port)
                    listener.ExclusiveAddressUse <- true
                    listener.Start()

                port

            let result = probe port
            Expect.equal result.ExitCode 0 "Teardown releases the reservation for another process"

            use outside = new TcpListener(IPAddress.Loopback, port)
            outside.ExclusiveAddressUse <- true
            outside.Start()
            assertUnavailable port)
