namespace ClaimGrind.Server

open ClaimGrind.HostSecurity
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open System
open System.Net
open System.Net.Http
open System.Threading
open ClaimGrind.Server.Composition

/// A probe has no runtime factory, database credential reader or schema/people mutation.
module internal WebProbe =
    let run (path: string) =
        task {
            let target, rootPath = Configuration.probeConfiguration ()

            let trusted =
                rootPath
                |> Option.map (
                    PrivateTrustRoot.load (
                        WebStartupProblem.InvalidSetting WebSetting.ProbeCaCertFile
                    )
                )

            try
                try
                    use transport = WebProbeTransport.create target trusted
                    use client = new HttpClient(transport, Timeout = TimeSpan.FromSeconds(5.))

                    use! response =
                        client.GetAsync(
                            Uri(target.Origin, path),
                            HttpCompletionOption.ResponseHeadersRead
                        )

                    return if response.StatusCode = HttpStatusCode.OK then 0 else 3
                with
                | :? HttpRequestException
                | :? OperationCanceledException -> return 3
            finally
                trusted |> Option.iter _.Dispose()
        }

    /// Probes the writer's private health socket and prints its answer: ready or not, and why.
    let runPrivate (socket: string) (path: string) =
        task {
            let connect =
                Func<
                    SocketsHttpConnectionContext,
                    CancellationToken,
                    Threading.Tasks.ValueTask<IO.Stream>
                 >
                    (fun _ token ->
                        Threading.Tasks.ValueTask<IO.Stream>(
                            task {
                                let unix =
                                    new Sockets.Socket(
                                        Sockets.AddressFamily.Unix,
                                        Sockets.SocketType.Stream,
                                        Sockets.ProtocolType.Unspecified
                                    )

                                try
                                    do!
                                        unix.ConnectAsync(
                                            Sockets.UnixDomainSocketEndPoint socket,
                                            token
                                        )

                                    return new Sockets.NetworkStream(unix, true) :> IO.Stream
                                with error ->
                                    unix.Dispose()
                                    return raise error
                            }
                        ))

            try
                use handler = new SocketsHttpHandler(ConnectCallback = connect)
                use client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds(5.))
                use! response = client.GetAsync(Uri("http://localhost" + path))
                let! body = response.Content.ReadAsStringAsync()
                Console.Out.WriteLine body
                return if response.StatusCode = HttpStatusCode.OK then 0 else 3
            with
            | :? HttpRequestException
            | :? OperationCanceledException
            | :? Sockets.SocketException -> return 3
        }
