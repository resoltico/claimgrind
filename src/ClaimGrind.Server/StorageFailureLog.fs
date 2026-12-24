namespace ClaimGrind.Server

open System
open System.Text.Json
open System.Threading
open ClaimGrind.Application

module internal StorageFailureLog =
    let private request = AsyncLocal<(CancellationToken * CancellationToken) option>()

    let clientDisconnected () =
        request.Value
        |> Option.exists (fun (client, stopping) ->
            client.IsCancellationRequested && not stopping.IsCancellationRequested)

    let withinRequest client stopping =
        let previous = request.Value
        request.Value <- Some(client, stopping)

        { new IDisposable with
            member _.Dispose() = request.Value <- previous
        }

    let attach (log: BoundedLog) =
        ClaimGrind.Application.Runtime.subscribeFailures (fun value ->
            if value.Classification <> FailureClass.Cancelled || not (clientDisconnected ()) then
                // Closed union tokens and internally generated GUIDs only. Never format exceptions.
                let line =
                    JsonSerializer.Serialize
                        {|
                            kind = "storageFailure"
                            attempt = value.Correlation
                            correlation = value.RequestCorrelation |> Option.toNullable
                            dependency = string value.Dependency
                            phase = string value.Phase
                            elapsedMs =
                                value.Elapsed
                                |> Option.map (fun elapsed -> int64 elapsed.TotalMilliseconds)
                                |> Option.toNullable
                            classification = string value.Classification
                        |}

                let counted (held: HeldLines) =
                    JsonSerializer.Serialize
                        {|
                            kind = "repeatedStorageFailure"
                            count = held.Count
                            dependency = string value.Dependency
                            phase = string value.Phase
                            classification = string value.Classification
                        |}

                log.Write(
                    LineGroup.Failure,
                    struct (value.Dependency, value.Phase, value.Classification),
                    line,
                    counted
                ))
