namespace ClaimGrind.Application

open System
open System.Threading
open System.Threading.Tasks
open ClaimGrind.Application.Storage
open ClaimGrind.Domain

module internal DigestDispatch =
    /// Sends an authorized digest once its evidence is acknowledged, before its deadline and only
    /// if the recipient is unchanged. SMTP itself cannot be undone by a change during the send.
    let deliver
        source
        installation
        (acknowledge: CancellationToken -> Task<bool>)
        (send:
            Released<EmailAddress * Map<DigestCountKind, int64>>
                -> CancellationToken
                -> Task<DigestRelayResult>)
        (authorization: DigestStorage.Authorization)
        (token: CancellationToken)
        =
        task {
            let mutable outcome = DigestOutcome.FailedBeforeAcceptance

            try
                let remaining = DigestStorage.remaining authorization

                if remaining > TimeSpan.Zero && not token.IsCancellationRequested then
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource token
                    deadline.CancelAfter remaining

                    match!
                        DisclosureRelease.releaseDigest
                            (acknowledge deadline.Token)
                            authorization.Payload
                    with
                    | Some released ->
                        let! addressed =
                            DigestStorage.stillAddressed
                                source
                                installation
                                authorization
                                deadline.Token

                        if addressed && not deadline.IsCancellationRequested then
                            outcome <- DigestOutcome.Unknown
                            let! relay = send released deadline.Token

                            outcome <-
                                match relay with
                                | DigestRelayResult.Accepted -> DigestOutcome.RelayAccepted
                                | DigestRelayResult.Refused -> DigestOutcome.FailedBeforeAcceptance
                                | DigestRelayResult.Uncertain -> DigestOutcome.Unknown
                    | _ -> ()
            with error ->
                FailureDiagnostics.report error

            return outcome
        }

    let run
        source
        installation
        cipher
        signer
        zone
        time
        ((witness: RecoveryWitness), admitted)
        (send:
            Released<EmailAddress * Map<DigestCountKind, int64>>
                -> CancellationToken
                -> Task<DigestRelayResult>)
        (record: DigestOutcome -> unit)
        (token: CancellationToken)
        =
        let finish attemptId outcome =
            task {
                use cleanup = new CancellationTokenSource(TimeSpan.FromSeconds 5.)

                try
                    let! settled =
                        DigestStorage.complete source installation attemptId outcome cleanup.Token

                    settled |> Option.iter record
                with error ->
                    // A later dispatcher reconciles authorizations whose completion is unavailable.
                    FailureDiagnostics.report error
            }

        // The authorization's evidence can be older than positions other requests acknowledged
        // since, so the dispatch is acknowledged at a fresh flushed position of the same primary.
        let acknowledge (authorization: DigestStorage.Authorization) ct =
            if WitnessPrimary.samePrimary admitted authorization.Evidence then
                task {
                    let refresh () =
                        DatabaseSession.read source ct (fun connection ->
                            WitnessPrimary.read connection ct)

                    let! current = refresh ()

                    let! acknowledged =
                        WitnessAcknowledgement.withFreshPosition
                            refresh
                            admitted
                            current
                            (fun primary ->
                                witness.AcknowledgeDispatch(
                                    primary,
                                    authorization.Occurrence.ScheduledDate,
                                    authorization.BusinessDate,
                                    authorization.Trail,
                                    ct
                                ))

                    return acknowledged = WitnessAdmission.Active
                }
            else
                Task.FromResult false

        let dispatch (authorization: DigestStorage.Authorization) =
            task {
                let! outcome =
                    deliver source installation (acknowledge authorization) send authorization token

                do! finish authorization.AttemptId outcome
            }

        task {
            do! DigestStorage.reconcile source installation token

            match! DigestStorage.candidates source installation zone time token with
            | Some(occurrence, actors) when not actors.IsEmpty ->
                let! isOpen = witness.DispatchOpen(admitted, occurrence.ScheduledDate, token)

                if isOpen then
                    for actor in actors do
                        if not token.IsCancellationRequested then
                            try
                                match!
                                    DigestStorage.authorize
                                        source
                                        installation
                                        cipher
                                        signer
                                        zone
                                        time
                                        occurrence
                                        actor
                                        token
                                with
                                | Some authorized -> do! dispatch authorized
                                // A crossed occurrence will get fresh discovery and admission on the next poll.
                                | None -> ()
                            with error ->
                                // In particular, an uncertain local commit must never reach SMTP.
                                FailureDiagnostics.report error
            | _ -> ()

            return! DigestStorage.summary source installation token
        }
