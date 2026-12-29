namespace ClaimGrind.Server

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Presentation
open ClaimGrind.Server.Composition
open Microsoft.Extensions.Hosting

module internal DigestService =
    let private log (sink: TextWriter) outcome =
        let category = DigestOutcome.token outcome

        let line =
            JsonSerializer.Serialize
                {|
                    kind = "digest"
                    outcome = category
                |}

        try
            sink.WriteLine line
        with _ ->
            ()

        WebMetrics.digest outcome

    let failureLine (failure: DigestSendFailure) =
        JsonSerializer.Serialize
            {|
                kind = "digest_send_failure"
                stage = DigestSendStage.token failure.Stage
                cause = DigestSendCause.token failure.Cause
                detail = DigestSendCause.detail failure.Cause |> Option.toObj
            |}

    let private logFailure (sink: TextWriter) failure =
        try
            sink.WriteLine(failureLine failure)
        with _ ->
            ()

    let runDue (sink: TextWriter) (origin: Uri) (runtime: IRuntime) (config: DigestConfiguration) =
        let language = config.Language
        let english = NativeCatalog.core LocalizationPolicy.defaultLanguage

        let entries, _ =
            LocalizationPolicy.load language [ english ] [ NativeCatalog.core language ]

        let catalog = Messages.catalog (Map.toList entries) |> Result.defaultWith invalidOp
        let link = Uri(origin, "/reminders?view=" + ReminderView.token ReminderView.Mine)

        let send (released: Released<EmailAddress * Map<DigestCountKind, int64>>) ct =
            let recipient, counts = released.Value
            let subject, body = DigestMessage.format catalog language link counts

            DigestSmtp.send
                (logFailure sink)
                config.Smtp
                (EmailAddress.format recipient)
                subject
                body
                ct

        let observe (summary: DigestRunSummary) =
            let outcomes =
                summary.Terminal
                |> Map.toSeq
                |> Seq.map (fun (outcome, count) -> DigestOutcome.token outcome, count)
                |> dict

            try
                sink.WriteLine(
                    JsonSerializer.Serialize(
                        {|
                            kind = "digest_runs"
                            inFlight = summary.InFlight
                            expired = summary.Expired
                            oldestUnsettledSeconds =
                                summary.OldestUnsettledAge
                                |> Option.map _.TotalSeconds
                                |> Option.toNullable
                            outcomes = outcomes
                        |}
                    )
                )
            with _ ->
                ()

        fun token ->
            task {
                let! summary = runtime.RunDigests(config.Time, send, log sink, token)
                observe summary
            }

type internal DigestService(work: CancellationToken -> Task<unit>, clock: TimeProvider) =
    inherit BackgroundService()

    override _.ExecuteAsync token =
        task {
            try
                while not token.IsCancellationRequested do
                    try
                        do! work token
                    with
                    | :? OperationCanceledException when token.IsCancellationRequested -> ()
                    | error -> RequestLog.reportException Console.Error error

                    let delay = TimeSpan.FromSeconds(float (300 + Random.Shared.Next(-30, 31)))
                    do! Task.Delay(delay, clock, token)
            with :? OperationCanceledException when token.IsCancellationRequested ->
                ()
        }
