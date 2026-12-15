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
