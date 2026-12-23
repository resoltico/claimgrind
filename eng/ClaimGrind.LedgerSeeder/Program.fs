/// Development tooling, never shipped: records a synthetic register through the product's own
/// service, so signing, chaining, compartments, projections and witness anchors come from the code
/// production runs, one commit and one anchor per operation. It must be the register's only
/// appender while it runs. Only its own connection turns synchronous commit off. With --via-cli it
/// sends the same plan through the CLI's batch command instead, for comparison with the HTTP path.
module ClaimGrind.LedgerSeeder.Program

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open System.Text.Json.Nodes
open Npgsql
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.HostSecurity
open ClaimGrind.Json
open ClaimGrind.Wire

let private setting name =
    match Environment.GetEnvironmentVariable name with
    | null
    | "" -> failwithf "Set %s as the writer does." name
    | value -> value

let private privateText maximum name =
    match PrivateFile.read maximum (setting name) with
    | Ok bytes ->
        try
            Text.Encoding.UTF8.GetString(bytes: byte array).Trim()
        finally
            Security.Cryptography.CryptographicOperations.ZeroMemory bytes
    | Error failure -> failwithf "%s is not a readable private file: %A" name failure

/// The seeder's own sessions commit without waiting for the disk; the server's settings and the
/// writer's own connections are unchanged.
let private seedingConnection (connection: string) =
    let settings = NpgsqlConnectionStringBuilder connection

    settings.Options <-
        (Option.ofObj settings.Options |> Option.defaultValue "")
        + " -c synchronous_commit=off"

    settings.ConnectionString

type private Options =
    {
        Cases: int
        First: int
        Workers: int
        Seed: int
        OwnerSubject: string
        ViaCli: string option
        RegisterService: string option
        /// Case work, notes, reminders and erasure need a human account, so a service client's
        /// comparison run records only the tasks a service may: opening, decisions and payments.
        ServiceTasksOnly: bool
        /// Runs the product's full continuous verification once and reports its cost, instead of
        /// seeding.
        AuditFull: bool
    }

let private usage =
    "Usage: --cases N [--first F] [--workers W] [--seed S] [--service-tasks-only] (--owner-subject SUBJECT | --via-cli PATH)"
    + " | --owner-subject SUBJECT --register-service CLIENT_ID | --owner-subject SUBJECT --audit-full"

let private parse (arguments: string array) =
    let rec go (options: Options) =
        function
        | "--cases" :: value :: rest -> go { options with Cases = int value } rest
        | "--first" :: value :: rest -> go { options with First = int value } rest
        | "--workers" :: value :: rest -> go { options with Workers = int value } rest
        | "--seed" :: value :: rest -> go { options with Seed = int value } rest
        | "--owner-subject" :: value :: rest -> go { options with OwnerSubject = value } rest
        | "--via-cli" :: value :: rest -> go { options with ViaCli = Some value } rest
        | "--audit-full" :: rest -> go { options with AuditFull = true } rest
        | "--service-tasks-only" :: rest -> go { options with ServiceTasksOnly = true } rest
        | "--register-service" :: value :: rest ->
            go
                { options with
                    RegisterService = Some value
                }
                rest
        | [] -> options
        | other :: _ -> failwithf "Unknown argument: %s. %s" other usage

    let options =
        go
            {
                Cases = 0
                First = 0
                Workers = 8
                Seed = 20261222
                OwnerSubject = ""
                ViaCli = None
                RegisterService = None
                ServiceTasksOnly = false
                AuditFull = false
            }
            (List.ofArray arguments)

    let valid =
        match options.RegisterService, options.ViaCli with
        | _ when options.AuditFull ->
            options.RegisterService.IsNone
            && options.ViaCli.IsNone
            && options.Cases = 0
            && options.OwnerSubject <> ""
        | Some _, None -> options.OwnerSubject <> ""
        | None, Some _ -> options.Cases > 0 && options.OwnerSubject = ""
        | None, None -> options.Cases > 0 && options.OwnerSubject <> ""
        | Some _, Some _ -> false

    if not valid || options.Workers < 1 || options.First < 0 then
        failwith usage

    options

/// Clients mint an operation's identity when they prepare it.
let private stamp (frame: JsonObject) =
    let operationId = Guid.CreateVersion7()
    frame["operationId"] <- JsonValue.Create(operationId.ToString "D")
    operationId

type private Tally() =
    let gate = obj ()
    let counts = Collections.Generic.Dictionary<string, int>()
    let mutable cases = 0

    member _.Accepted name =
        lock gate (fun () ->
            counts[name] <-
                (match counts.TryGetValue name with
                 | true, count -> count
                 | _ -> 0)
                + 1)

    member _.CaseDone() =
        lock gate (fun () ->
            cases <- cases + 1
            cases)

    member _.Counts =
        lock gate (fun () ->
            counts |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.sort |> List.ofSeq)

/// Where a case's operations go, in order.
type private Sender =
    abstract Send: (string * JsonObject) list -> Task<unit>
    abstract ReviewToken: Guid -> Task<string>

let private inProcess services (tally: Tally) =
    { new Sender with
        member _.Send frames =
            task {
                for name, frame in frames do
                    let bytes = Text.Encoding.UTF8.GetBytes(frame.ToJsonString())

                    let submission =
                        match
                            Codec.decode
                                Limits.MaximumRequestBytes
                                OperationSubmissionCodecs.submission
                                bytes
                        with
                        | Error problem ->
                            failwithf "The synthetic %s frame does not decode: %A" name problem
                        | Ok submission -> submission

                    let execute () =
                        Service.Disclosure.executeSubmission
                            services
                            submission
                            CancellationToken.None

                    let! reply = execute ()

                    // A recorded change the witness has not anchored yet is sent once more after
                    // the stated delay, as the CLI and Web client do; the reply confirms it.
                    let! reply =
                        match reply.Value.Outcome with
                        | ExecuteResult.CommittedUnanchored ->
                            task {
                                do!
                                    Task.Delay(
                                        TimeSpan.FromSeconds(
                                            float ApplicationReplyHttp.unwitnessedRetryAfterSeconds
                                        )
                                    )

                                return! execute ()
                            }
                        | _ -> Task.FromResult reply

                    match reply.Value.Outcome with
                    | ExecuteResult.Accepted _ -> tally.Accepted name
                    | other -> failwithf "%s was not accepted: %A" name other
            }

        member _.ReviewToken caseId =
            task {
                let! reply =
                    Service.Disclosure.get
                        services
                        {
                            CaseGetRequest.Target =
                                CaseSelector.Id(CaseId.create caseId |> Option.get)
                        }
                        CancellationToken.None

                match reply.Value with
                | Outcome.Succeeded(model: CaseReadModel) ->
                    return
                        model.ErasureReviewToken
                        |> Option.defaultWith (fun () ->
                            failwith "The case offers no erasure review.")
                | other -> return failwithf "The case read failed before erasure: %A" other
            }
    }

/// One `batch` run: a frame per line in, a reply per line out.
let private batch (cli: string) (frames: JsonObject list) =
    task {
        let start =
            ProcessStartInfo(
                cli,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        start.ArgumentList.Add "batch"
        use child = Process.Start start |> nonNull
        let output = child.StandardOutput.ReadToEndAsync()
        let errors = child.StandardError.ReadToEndAsync()

        for frame in frames do
            do! child.StandardInput.WriteAsync(frame.ToJsonString() + "\n")

        child.StandardInput.Close()
        do! child.WaitForExitAsync()
        let! output = output
        let! errors = errors

        let replies =
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun line -> JsonNode.Parse line |> nonNull)

        if child.ExitCode <> 0 || replies.Length <> frames.Length then
            failwithf
                "The CLI batch exited %d with %d of %d replies: %s"
                child.ExitCode
                replies.Length
                frames.Length
                (errors.Substring(0, min 600 errors.Length)
                 + (output.Split('\n')
                    |> Array.filter (fun line -> not (line.Contains "\"kind\":\"ACCEPTED\""))
                    |> String.concat "\n"))

        return replies
    }

let private request endpoint (input: JsonObject) =
    JsonObject(
        dict
            [
                "endpoint", JsonValue.Create(endpoint: string) :> JsonNode
                "input", input :> JsonNode
            ]
    )

let rec private find (name: string) (node: JsonNode | null) : JsonNode option =
    match node with
    | :? JsonObject as value ->
        match (value: JsonNode)[name] with
        | null -> value |> Seq.tryPick (fun pair -> find name pair.Value)
        | found -> Some found
    | :? JsonArray as values -> values |> Seq.tryPick (find name)
    | _ -> None

let private viaCli cli (tally: Tally) =
    { new Sender with
        member _.Send frames =
            task {
                let! replies =
                    batch
                        cli
                        (frames |> List.map (fun (_, frame) -> request "operation.execute" frame))

                for (name, _), (reply: JsonNode) in List.zip frames (List.ofArray replies) do
                    match
                        reply["result"]
                        |> Option.ofObj
                        |> Option.bind (fun result -> find "kind" result["outcome"])
                    with
                    | Some kind when kind.GetValue<string>() = "ACCEPTED" -> tally.Accepted name
                    | _ -> failwithf "%s was not accepted: %s" name (reply.ToJsonString())
            }

        member _.ReviewToken caseId =
            task {
                let target =
                    JsonObject(
                        dict
                            [
                                "kind", JsonValue.Create "ID" :> JsonNode
                                "caseId", JsonValue.Create(caseId.ToString "D")
                            ]
                    )

                let! (replies: JsonNode array) =
                    batch
                        cli
                        [ request "case.get" (JsonObject(dict [ "target", target :> JsonNode ])) ]

                match find "erasureReviewToken" replies[0] with
                | Some token -> return token.GetValue<string>()
                | None ->
                    return
                        failwithf
                            "The case offers no erasure review: %s"
                            (replies[0].ToJsonString())
            }
    }

let private serviceTasks = [ "case.decide"; "case.recordPayment" ]

let private record (sender: Sender) (tally: Tally) (options: Options) (watch: Stopwatch) index =
    task {
        let opening = Plan.opening index
        let caseId = stamp opening
        let mutable pending = [ "case.open", opening ]

        for step in Plan.after options.Seed index do
            match step with
            | Plan.Submit(name, _) when
                options.ServiceTasksOnly && not (List.contains name serviceTasks)
                ->
                ()
            | Plan.Submit(name, input) ->
                let frame = input caseId
                stamp frame |> ignore
                pending <- pending @ [ name, frame ]
            | Plan.Erase _ when options.ServiceTasksOnly -> ()
            | Plan.Erase revision ->
                do! sender.Send pending
                pending <- []
                let! token = sender.ReviewToken caseId
                let frame = Plan.erasure caseId revision token
                stamp frame |> ignore
                do! sender.Send [ "case.erase", frame ]

        if not pending.IsEmpty then
            do! sender.Send pending

        let finished = tally.CaseDone()

        if finished % 1000 = 0 then
            eprintfn "%d cases in %.1f s" finished watch.Elapsed.TotalSeconds
    }

/// Registers a service client with the roles the plan needs apart from erasure, which only a
/// human data steward may record, for the CLI comparison.
let private registerService (sender: Sender) issuer clientId =
    task {
        let register =
            JsonObject(
                dict
                    [
                        "task", JsonValue.Create "people.register" :> JsonNode
                        "binding",
                        JsonObject(
                            dict
                                [
                                    "kind", JsonValue.Create "PEOPLE" :> JsonNode
                                    "expectedRevision", JsonValue.Create 0L
                                ]
                        )
                        "inputs",
                        JsonObject(
                            dict
                                [
                                    "input:principal.kind", JsonValue.Create "SERVICE" :> JsonNode
                                    "input:principal.issuer", JsonValue.Create(issuer: string)
                                    "input:principal.subject", JsonValue.Create(clientId: string)
                                    "input:profile.displayName",
                                    JsonValue.Create "Synthetic service"
                                ]
                        )
                    ]
            )

        let actorId = stamp register
        do! sender.Send [ "people.register", register ]

        for revision, role in [ 1L, "CASE_HANDLER"; 2L, "PAYMENT_RECORDER" ] do
            let grant =
                JsonObject(
                    dict
                        [
                            "task", JsonValue.Create "people.grant" :> JsonNode
                            "binding",
                            JsonObject(
                                dict
                                    [
                                        "kind", JsonValue.Create "PEOPLE" :> JsonNode
                                        "actorId", JsonValue.Create(actorId.ToString "D")
                                        "expectedRevision", JsonValue.Create revision
                                    ]
                            )
                            "inputs",
                            JsonObject(
                                dict
                                    [
                                        "input:role", JsonValue.Create(role: string) :> JsonNode
                                        "input:scope",
                                        JsonObject(
                                            dict
                                                [
                                                    "kind",
                                                    JsonValue.Create "INSTALLATION" :> JsonNode
                                                ]
                                        )
                                    ]
                            )
                        ]
                )

            stamp grant |> ignore
            do! sender.Send [ "people.grant", grant ]
    }

let private openService (options: Options) (connection: string -> string) =
    task {
        let masterKey =
            match PrivateFile.read MasterKey.Size (setting "CLAIMGRIND_DATA_KEY_FILE") with
            | Ok bytes ->
                try
                    MasterKey.admit bytes
                    |> Option.defaultWith (fun () -> failwith "Invalid data key.")
                finally
                    Security.Cryptography.CryptographicOperations.ZeroMemory bytes
            | Error failure -> failwithf "The data key file is not readable: %A" failure

        let ledgerKey =
            LedgerSigningKey.admit (privateText 16384 "CLAIMGRIND_LEDGER_KEY_FILE")
            |> Option.defaultWith (fun () -> failwith "Invalid ledger key.")

        let! opened =
            Runtime.openWitnessedConnection
                (connection (privateText 8192 "CLAIMGRIND_CONNECTION_FILE"))
                (privateText 8192 "CLAIMGRIND_WITNESS_CONNECTION_FILE")
                masterKey
                ledgerKey
                CancellationToken.None

        let runtime =
            match opened with
            | Ok runtime -> runtime
            | Error fault -> failwithf "The register did not open: %A" fault

        match! Runtime.witnessAdmission runtime CancellationToken.None with
        | Storage.WitnessAdmission.Active -> ()
        | other -> failwithf "The witness does not admit writes: %A" other

        let owner =
            PrincipalKey.human (setting "CLAIMGRIND_OIDC_ISSUER") options.OwnerSubject
            |> Result.defaultWith (fun problem -> failwithf "Invalid owner: %A" problem)

        return runtime, Runtime.service runtime ignore BuildIdentity.current.Version owner
    }

/// The container's peak memory, where the cgroup reports one.
let private cgroupPeak () =
    let path = "/sys/fs/cgroup/memory.peak"

    if IO.File.Exists path then
        IO.File.ReadAllText(path).Trim()
    else
        "null"

/// One full verification through the auditor login, as the writer's scheduled check runs it, with
/// the process's own time, GC and memory figures.
let private auditFull (options: Options) =
    task {
        let! runtime, _ = openService options id

        try
            let! opened =
                Runtime.openAuditor
                    runtime
                    (privateText 8192 "CLAIMGRIND_AUDITOR_CONNECTION_FILE")
                    CancellationToken.None

            use auditor =
                match opened with
                | Ok auditor -> auditor
                | Error fault -> failwithf "The auditor did not open: %A" fault

            let collections () =
                [| 0; 1; 2 |] |> Array.map GC.CollectionCount

            let before = collections ()
            let allocatedBefore = GC.GetTotalAllocatedBytes true
            let pausedBefore = GC.GetTotalPauseDuration()
            let watch = Stopwatch.StartNew()

            let! outcome =
                auditor.Check(AuditCheck.Full, DateTimeOffset.UtcNow, CancellationToken.None)

            watch.Stop()
            let after = collections ()
            let info = GC.GetGCMemoryInfo GCKind.Any

            printfn
                "{\"outcome\":\"%s\",\"seconds\":%.2f,\"gcPauseSeconds\":%.2f,\"collections\":[%d,%d,%d],\"allocatedMiB\":%d,\"heapMiB\":%d,\"peakWorkingSetMiB\":%d,\"cgroupMemoryPeak\":%s,\"processors\":%d,\"serverGC\":%b}"
                (match outcome with
                 | AuditOutcome.Passed -> "PASSED"
                 | AuditOutcome.Diverged _ -> "DIVERGED")
                watch.Elapsed.TotalSeconds
                (GC.GetTotalPauseDuration() - pausedBefore).TotalSeconds
                (after[0] - before[0])
                (after[1] - before[1])
                (after[2] - before[2])
                ((GC.GetTotalAllocatedBytes true - allocatedBefore) / 1048576L)
                (info.HeapSizeBytes / 1048576L)
                (Process.GetCurrentProcess().PeakWorkingSet64 / 1048576L)
                (cgroupPeak ())
                Environment.ProcessorCount
                System.Runtime.GCSettings.IsServerGC
        finally
            runtime.Dispose()
    }

[<EntryPoint>]
let main arguments =
    let options = parse arguments

    // The writer's storageFailure fields, so a refused or unanchored change names the dependency,
    // phase and budget that failed. The writer's own log lives in the server adapter.
    use _failures =
        Runtime.subscribeFailures (fun value ->
            eprintfn
                "%s"
                (Text.Json.JsonSerializer.Serialize
                    {|
                        kind = "storageFailure"
                        attempt = value.Correlation
                        dependency = string value.Dependency
                        phase = string value.Phase
                        elapsedMs =
                            value.Elapsed
                            |> Option.map (fun elapsed -> int64 elapsed.TotalMilliseconds)
                            |> Option.toNullable
                        classification = string value.Classification
                    |}))

    // Witness outages and recoveries, as the writer's security log names them (details left out).
    use _events =
        Runtime.subscribeSecurityEvents (fun value ->
            eprintfn
                "%s"
                (Text.Json.JsonSerializer.Serialize
                    {|
                        kind = "securityEvent"
                        event = string value.Event
                        count = value.Count
                    |}))

    if options.AuditFull then
        (auditFull options).GetAwaiter().GetResult()
        exit 0

    (task {
        let tally = Tally()

        let! runtime, sender =
            task {
                match options.ViaCli with
                | Some cli -> return None, viaCli cli tally
                | None ->
                    let! runtime, services = openService options seedingConnection
                    return Some runtime, inProcess services tally
            }

        try
            match options.RegisterService with
            | Some clientId ->
                do! registerService sender (setting "CLAIMGRIND_OIDC_ISSUER") clientId
                printfn "{\"registered\":\"%s\"}" clientId
            | None ->
                let watch = Stopwatch.StartNew()
                let last = options.First + options.Cases - 1
                let mutable next = options.First - 1

                let worker () =
                    task {
                        let mutable running = true

                        while running do
                            let index = Interlocked.Increment &next

                            if index > last then
                                running <- false
                            else
                                do! record sender tally options watch index
                    }

                let! _ = Task.WhenAll(Array.init options.Workers (fun _ -> worker ()))

                let counts =
                    tally.Counts
                    |> List.map (fun (name, count) -> sprintf "\"%s\":%d" name count)
                    |> String.concat ","

                printfn
                    "{\"cases\":%d,\"first\":%d,\"workers\":%d,\"via\":\"%s\",\"seconds\":%.1f,\"accepted\":{%s}}"
                    options.Cases
                    options.First
                    options.Workers
                    (if options.ViaCli.IsSome then "cli" else "service")
                    watch.Elapsed.TotalSeconds
                    counts
        finally
            runtime |> Option.iter (fun (runtime: IRuntime) -> runtime.Dispose())

        return 0
    })
        .GetAwaiter()
        .GetResult()
