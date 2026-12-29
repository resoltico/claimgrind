/// Ports of this host for test services. Nothing else on the host takes one at random, because they
/// lie outside its ephemeral ranges.
module internal ClaimGrind.TestSupport.FixturePorts

open System
open System.IO
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.Globalization
open System.Net
open System.Net.Sockets
open System.Text
open Docker.DotNet.Models

let private ephemeralRanges =
    lazy
        let text, expected =
            if OperatingSystem.IsLinux() then
                File.ReadAllText "/proc/sys/net/ipv4/ip_local_port_range", 2
            elif OperatingSystem.IsMacOS() then
                let start =
                    ProcessStartInfo(
                        "/usr/sbin/sysctl",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    )

                for argument in
                    [
                        "-n"
                        "net.inet.ip.portrange.first"
                        "net.inet.ip.portrange.last"
                        "net.inet.ip.portrange.hifirst"
                        "net.inet.ip.portrange.hilast"
                    ] do
                    start.ArgumentList.Add argument

                let result = BoundedProcess.run start None 1024 5000

                if result.ExitCode <> 0 then
                    invalidOp "Cannot read acceptance host ephemeral port ranges."

                Encoding.UTF8.GetString result.StandardOutput, 4
            else
                invalidOp "Acceptance fixture ports require Linux or macOS."

        let values =
            text.Split([| ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun value -> Int32.Parse(value, CultureInfo.InvariantCulture))

        if values.Length <> expected then
            invalidOp "Unexpected acceptance host ephemeral port ranges."

        values
        |> Array.chunkBySize 2
        |> Array.map (fun pair ->
            let first, last = pair[0], pair[1]

            if first < 1 || last > 65535 || first > last then
                invalidOp "Invalid acceptance host ephemeral port range."

            first, last)

let private portBounds =
    match Environment.GetEnvironmentVariable "CLAIMGRIND_ACCEPTANCE_PORT_RANGE" with
    | null -> 10000, 32767
    | raw ->
        let invalid () =
            invalidOp "CLAIMGRIND_ACCEPTANCE_PORT_RANGE must be FIRST-LAST within 10000-32767."

        match raw.Split('-') with
        | [| first; last |] ->
            match
                Int32.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture),
                Int32.TryParse(last, NumberStyles.None, CultureInfo.InvariantCulture)
            with
            | (true, first), (true, last) when first >= 10000 && last <= 32767 && first <= last ->
                first, last
            | _ -> invalid ()
        | _ -> invalid ()

// The public origin and subprocess listener must be known before either can bind.
// Keep the advisory lock through listener teardown and across restarts. Keep the lock
// files in place: unlinking one would let another process lock a different inode.
let private portLocks =
    lazy
        let path =
            Path.Combine("/tmp", "claimgrind-acceptance-ports-" + Environment.UserName)

        Directory.CreateDirectory(
            path,
            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
        )
        |> ignore

        path

type Port internal (number: int, reservation: FileStream) =
    member _.Number = number
    member _.Https = "https://localhost:" + number.ToString(CultureInfo.InvariantCulture)
    member _.Http = "http://localhost:" + number.ToString(CultureInfo.InvariantCulture)

    interface IDisposable with
        member _.Dispose() = reservation.Dispose()

/// `localhost` can name either address, so another program must hold the port on neither.
let private loopback =
    [
        IPAddress.Loopback
        if Socket.OSSupportsIPv6 then
            IPAddress.IPv6Loopback
    ]

let private reserve (candidate: int) =
    let path =
        Path.Combine(portLocks.Value, candidate.ToString("D", CultureInfo.InvariantCulture))

    let reservation =
        try
            Some(
                new FileStream(
                    path,
                    FileStreamOptions(
                        Mode = FileMode.OpenOrCreate,
                        Access = FileAccess.ReadWrite,
                        Share = FileShare.None,
                        UnixCreateMode = Nullable(UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
                    )
                )
            )
        with :? IOException as error when error.HResult = 11 || error.HResult = 35 ->
            // EAGAIN/EWOULDBLOCK on Linux and macOS respectively.
            None

    reservation
    |> Option.bind (fun lease ->
        try
            for address in loopback do
                use listener = new TcpListener(address, candidate)
                listener.ExclusiveAddressUse <- true
                listener.Start()

            Some(new Port(candidate, lease))
        with
        | :? SocketException as error when error.SocketErrorCode = SocketError.AddressAlreadyInUse ->
            lease.Dispose()
            None
        | error ->
            lease.Dispose()
            raise error)

let port () =
    let first, last = portBounds

    seq { first..last }
    |> Seq.filter (fun candidate ->
        // Chromium blocks Amanda port 10080.
        candidate <> 10080
        && (ephemeralRanges.Value
            |> Array.forall (fun (start, finish) -> candidate < start || candidate > finish)))
    |> Seq.tryPick reserve
    |> Option.defaultWith (fun () ->
        invalidOp
            $"No acceptance service port is available in {first}-{last} outside the ephemeral ranges.")

let private containerPorts = ConcurrentBag<Port>()

/// Publishes every bound container port on one host port that `next` gives, on 127.0.0.1 only.
///
/// Left to choose, Docker Desktop publishes on every address and takes ports from a range in which
/// programs of the host already listen on 127.0.0.1. Publishing then succeeds, but a test that asks
/// 127.0.0.1 reaches the other program. A taken port on 127.0.0.1 itself refuses to start the container.
let publishOn (next: unit -> int) (parameters: CreateContainerParameters) =
    let host = nonNull parameters.HostConfig

    host.PortBindings <-
        Dictionary(
            host.PortBindings
            |> Seq.map (fun binding ->
                KeyValuePair(
                    binding.Key,
                    ResizeArray
                        [
                            PortBinding(
                                HostIP = string IPAddress.Loopback,
                                HostPort = (next ()).ToString CultureInfo.InvariantCulture
                            )
                        ]
                    :> IList<PortBinding>
                ))
        )

/// Publishes on reserved ports. Their reservations end with the test process, so a container that
/// restarts finds its ports free.
let publish (parameters: CreateContainerParameters) =
    publishOn
        (fun () ->
            let reserved = port ()
            containerPorts.Add reserved
            reserved.Number)
        parameters
