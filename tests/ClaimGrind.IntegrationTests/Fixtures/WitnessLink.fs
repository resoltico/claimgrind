/// A network path between a witness client and the witness container that a test can lengthen,
/// silence or restore. It relays bytes unread, so TLS and authentication run end to end.
module ClaimGrind.IntegrationTests.WitnessLink

open System
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks

type internal Link(host: string, port: int, roundTrip: TimeSpan) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let stopping = new CancellationTokenSource()
    let mutable silent = false
    let mutable accepted = 0
    let mutable trigger: (byte array list * bool) option = None
    let oneWay = roundTrip / 2.

    /// Goes silent with the armed statement, which still arrives if it was armed to.
    let last (bytes: byte array) =
        match Volatile.Read &trigger with
        | Some(next :: rest, arrives) when bytes.AsSpan().IndexOf(ReadOnlySpan next) >= 0 ->
            if rest.IsEmpty then
                Volatile.Write(&trigger, None)
                Volatile.Write(&silent, true)
                arrives
            else
                Volatile.Write(&trigger, Some(rest, arrives))
                false
        | _ -> false

    /// Delivers each chunk one way-delay after it was read, so chunks in flight overlap as they do
    /// on a real path. The first delivery also carries the connection's own handshake.
    let relay (source: NetworkStream) (target: NetworkStream) (handshake: TimeSpan) =
        let chunks = Channel.CreateUnbounded<struct (int64 * byte array)>()

        let read =
            task {
                try
                    let buffer = Array.zeroCreate<byte> 65536
                    let mutable first = true
                    let mutable reading = true

                    while reading do
                        let! count = source.ReadAsync(Memory buffer, stopping.Token)

                        if count = 0 then
                            reading <- false
                        else
                            let delay = if first then oneWay + handshake else oneWay
                            first <- false

                            let due =
                                TimeProvider.System.GetTimestamp()
                                + int64 (
                                    delay.TotalSeconds
                                    * float TimeProvider.System.TimestampFrequency
                                )

                            do! chunks.Writer.WriteAsync(struct (due, buffer[.. count - 1]))
                finally
                    chunks.Writer.TryComplete() |> ignore
            }

        let write =
            task {
                let mutable delivering = true

                while delivering do
                    let! available = chunks.Reader.WaitToReadAsync stopping.Token

                    if not available then
                        delivering <- false
                    else
                        let! struct (due, bytes) = chunks.Reader.ReadAsync stopping.Token

                        let wait =
                            TimeProvider.System.GetElapsedTime(
                                TimeProvider.System.GetTimestamp(),
                                due
                            )

                        if wait > TimeSpan.Zero then
                            do! Task.Delay(wait, stopping.Token)

                        let arrives = last bytes

                        // A silent path loses the bytes and tells neither end.
                        if arrives || not (Volatile.Read &silent) then
                            do! target.WriteAsync(ReadOnlyMemory bytes, stopping.Token)
            }

        Task.WhenAll(read, write)

    let serve (client: TcpClient) =
        task {
            use client = client

            try
                use server = new TcpClient(NoDelay = true)
                client.NoDelay <- true
                do! server.ConnectAsync(host, port, stopping.Token)
                use near = client.GetStream()
                use far = server.GetStream()
                let! _ = Task.WhenAny(relay near far roundTrip, relay far near TimeSpan.Zero)

                // Nor does a silent path tell one end that the other closed.
                while Volatile.Read &silent do
                    do! Task.Delay(50, stopping.Token)
            with
            | :? IOException
            | :? SocketException
            | :? ObjectDisposedException
            | :? OperationCanceledException -> ()
        }

    do listener.Start()

    let serving =
        task {
            try
                while not stopping.IsCancellationRequested do
                    let! client = listener.AcceptTcpClientAsync stopping.Token
                    Interlocked.Increment &accepted |> ignore
                    Task.Run(fun () -> serve client :> Task) |> ignore
            with
            | :? OperationCanceledException
            | :? ObjectDisposedException -> ()
        }

    member _.Port = (listener.LocalEndpoint :?> IPEndPoint).Port
    member _.Accepted = Volatile.Read &accepted
    /// From now on no byte arrives at either end, on open and new connections alike.
    member _.Silence() = Volatile.Write(&silent, true)

    /// Silences the path when a client has sent these texts one after another, which needs a
    /// connection without TLS. The last one itself arrives or is lost too.
    member _.SilenceAt(statements: string list, arrives: bool) =
        Volatile.Write(
            &trigger,
            Some(
                statements |> List.map (fun (text: string) -> Text.Encoding.ASCII.GetBytes text),
                arrives
            )
        )

    member _.Silenced = Volatile.Read &silent
    member _.Restore() = Volatile.Write(&silent, false)

    interface IDisposable with
        member _.Dispose() =
            stopping.Cancel()
            listener.Stop()
            serving.GetAwaiter().GetResult()
            stopping.Dispose()
