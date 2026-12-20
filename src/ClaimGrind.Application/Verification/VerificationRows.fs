namespace ClaimGrind.Application.Verification

open ClaimGrind.Application.Reads

open ClaimGrind.Application.Storage

open ClaimGrind.Application.Execution

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

open ClaimGrind.Application
open ClaimGrind.Application.Verification.VerificationChecks

[<NoEquality; NoComparison>]
type private ProjectionScan<'value, 'state> =
    {
        Read: Npgsql.NpgsqlDataReader -> (unit -> 'value)
        Append: 'state -> 'value -> Result<'state, VerificationDivergence>
        Initial: 'state
        Finding: VerificationFinding
    }

module internal VerificationRows =
    let capture sequence finding read =
        try
            VerificationChecks.capture sequence finding read
        with
        | :? LedgerSignatureException -> Error(divergence sequence VerificationFinding.Signature)
        | :? LedgerAttributionException ->
            Error(divergence sequence VerificationFinding.LedgerAttribution)
        | :? RecordCorruptException -> Error(divergence sequence finding)

    let private grant row =
        let role =
            (Vocabulary.tryParse Role.vocabulary) (DatabaseSession.value<string> 1 row)
            |> Option.defaultWith (fun () ->
                raise (RecordCorruptException "Invalid projected role."))

        (DatabaseSession.value<System.Guid> 0 row
         |> DatabaseSession.admitted ActorId.create),
        role,
        (DatabaseSession.optional<System.Guid> 2 row
         |> Option.map (DatabaseSession.admitted CaseId.create))

    let private fold
        connection
        sql
        (scan: ProjectionScan<'value, 'state>)
        (token: System.Threading.CancellationToken)
        =
        task {
            use statement = DatabaseSession.statement connection sql [||]
            use! reader = statement.ExecuteReaderAsync(token)
            let read = scan.Read reader
            let mutable state = Ok scan.Initial
            let mutable reading = true

            while reading && Result.isOk state do
                let! found = reader.ReadAsync(token)

                if not found then
                    reading <- false
                else
                    state <-
                        state
                        |> Result.bind (fun state ->
                            capture None scan.Finding read |> Result.bind (scan.Append state))

            return state
        }

    let cases
        connection
        installationId
        (families: Result<Map<CaseId, FamilyProjectionDelta>, VerificationDivergence>)
        token
        =
        task {
            let expected = Replay.caseRecords families

            let basic (record: StoredCase) =
                record.CaseId, record.Snapshot, record.SnapshotBytes

            let bases = expected |> Result.map (Map.map (fun _ record -> basic record))

            let! checkedCases =
                fold
                    connection
                    ($"SELECT {Projections.caseColumns} FROM claimgrind.cases c ORDER BY case_id")
                    {
                        Read = DatabaseSession.namedRow
                        Append =
                            fun (seen, workIndexes) row ->
                                result {
                                    let! status =
                                        capture
                                            None
                                            VerificationFinding.CaseStatusProjection
                                            (fun () -> Projections.caseStatus row)

                                    let! progress =
                                        capture
                                            None
                                            VerificationFinding.CaseProgressProjection
                                            (fun () -> Projections.caseProgress row)

                                    let! changedAt =
                                        capture
                                            None
                                            VerificationFinding.CaseChangedAtProjection
                                            (fun () -> Projections.caseChangedAt row)

                                    let! searchText =
                                        capture
                                            None
                                            VerificationFinding.CaseSearchProjection
                                            (fun () -> Projections.caseSearchText row)

                                    let! receivedOn =
                                        capture
                                            None
                                            VerificationFinding.CaseReceivedOnProjection
                                            (fun () -> Projections.caseReceivedOn row)

                                    let! claimedAmount =
                                        capture
                                            None
                                            VerificationFinding.CaseClaimedAmountProjection
                                            (fun () -> Projections.caseClaimedAmount row)

                                    let! claimedCurrency =
                                        capture
                                            None
                                            VerificationFinding.CaseClaimedCurrencyProjection
                                            (fun () -> Projections.caseClaimedCurrency row)

                                    let! payableAmount =
                                        capture
                                            None
                                            VerificationFinding.CasePayableAmountProjection
                                            (fun () -> Projections.casePayableAmount row)

                                    let! outcome =
                                        capture
                                            None
                                            VerificationFinding.CaseOutcomeProjection
                                            (fun () -> Projections.caseOutcome row)

                                    let! paymentReview =
                                        capture
                                            None
                                            VerificationFinding.CasePaymentReviewProjection
                                            (fun () ->
                                                DatabaseSession.namedOptional<bool>
                                                    "payment_review"
                                                    row)

                                    let! payableCurrency =
                                        capture
                                            None
                                            VerificationFinding.CasePayableCurrencyProjection
                                            (fun () -> Projections.casePayableCurrency row)

                                    let! responsible =
                                        capture
                                            None
                                            VerificationFinding.CaseWorkProjection
                                            (fun () -> Projections.caseResponsibleActor row)

                                    let! followUp =
                                        capture
                                            None
                                            VerificationFinding.CaseWorkProjection
                                            (fun () -> Projections.caseFollowUp row)

                                    let! deadlineDue =
                                        capture
                                            None
                                            VerificationFinding.CaseWorkProjection
                                            (fun () -> Projections.caseDeadlineDue row)

                                    let! workSearchText =
                                        capture
                                            None
                                            VerificationFinding.CaseWorkProjection
                                            (fun () ->
                                                DatabaseSession.namedOptional<string>
                                                    "work_search_text"
                                                    row)

                                    let index: CaseIndex =
                                        {
                                            Responsible = responsible
                                            FollowUp = followUp
                                            DeadlineDue = deadlineDue
                                            Status = status
                                            Progress = progress
                                            ChangedAt = changedAt
                                            SearchText = searchText
                                            WorkSearchText = workSearchText
                                            ReceivedOn = receivedOn
                                            Claimed =
                                                Projections.indexedMoney
                                                    claimedAmount
                                                    claimedCurrency
                                            PaymentReview = paymentReview
                                            Outcome = outcome
                                            Payable =
                                                Projections.indexedMoney
                                                    payableAmount
                                                    payableCurrency
                                        }

                                    let! record =
                                        capture None VerificationFinding.CaseProjection (fun () ->
                                            Projections.caseRowWithIndex installationId index row)

                                    let! expectedRows = expected

                                    let! expectedRow =
                                        Map.tryFind record.CaseId expectedRows
                                        |> known None VerificationFinding.CaseProjection

                                    do!
                                        ProjectionVerification.column
                                            VerificationFinding.CaseProjection
                                            basic
                                            expectedRow
                                            record

                                    let column finding get =
                                        ProjectionVerification.column finding get expectedRow record

                                    do! column VerificationFinding.CaseProjection _.ReportDates

                                    do!
                                        column VerificationFinding.CaseStatusProjection (fun row ->
                                            row.Index.Status)

                                    do!
                                        column
                                            VerificationFinding.CaseProgressProjection
                                            (fun row -> row.Index.Progress)

                                    do!
                                        column
                                            VerificationFinding.CaseChangedAtProjection
                                            (fun row -> row.Index.ChangedAt)

                                    do!
                                        column VerificationFinding.CaseSearchProjection (fun row ->
                                            row.Index.SearchText)

                                    do!
                                        column
                                            VerificationFinding.CaseReceivedOnProjection
                                            (fun row -> row.Index.ReceivedOn)

                                    do!
                                        column
                                            VerificationFinding.CaseClaimedAmountProjection
                                            (fun row -> row.Index.Claimed |> Option.map Money.value)

                                    do!
                                        column
                                            VerificationFinding.CaseClaimedCurrencyProjection
                                            (fun row ->
                                                row.Index.Claimed |> Option.map Money.currency)

                                    do!
                                        column
                                            VerificationFinding.CasePayableAmountProjection
                                            (fun row -> row.Index.Payable |> Option.map Money.value)

                                    do!
                                        column
                                            VerificationFinding.CasePayableCurrencyProjection
                                            (fun row ->
                                                row.Index.Payable |> Option.map Money.currency)

                                    do!
                                        column
                                            VerificationFinding.CasePaymentReviewProjection
                                            (fun row -> row.Index.PaymentReview)

                                    do!
                                        column VerificationFinding.CaseOutcomeProjection (fun row ->
                                            row.Index.Outcome)

                                    let! bases = bases

                                    let! seen =
                                        ProjectionVerification.row
                                            VerificationFinding.CaseProjection
                                            (fun (id, _, _) -> id)
                                            bases
                                            seen
                                            (basic record)

                                    return
                                        seen,
                                        (record.CaseId,
                                         record.Index.Responsible,
                                         record.Index.FollowUp,
                                         record.Index.DeadlineDue,
                                         record.Index.WorkSearchText)
                                        :: workIndexes

                                }
                        Initial = Set.empty, []
                        Finding = VerificationFinding.CaseProjection
                    }
                    token

            return
                checkedCases
                |> Result.bind (fun (seen, workIndexes) ->
                    expected
                    |> Result.bind (fun expected ->
                        ProjectionVerification.finishRows
                            VerificationFinding.CaseProjection
                            expected
                            seen)
                    |> Result.map (fun () -> List.rev workIndexes))
        }

    let private compareRows connection finding key expected sql read token =
        task {
            let scan =
                {
                    Read = fun reader () -> DatabaseSession.row reader |> read
                    Append = ProjectionVerification.row finding key expected
                    Initial = Set.empty
                    Finding = finding
                }

            let! seen = fold connection sql scan token
            return seen |> Result.bind (ProjectionVerification.finishRows finding expected)
        }

    let people
        connection
        (people: Result<Map<ActorId, PersonProjection>, VerificationDivergence>)
        token
        =
        task {
            match people with
            | Error finding -> return Error finding
            | Ok expected ->
                let identities =
                    expected
                    |> Map.map (fun _ row ->
                        { row.Actor with Profile = None },
                        PrincipalKey.naturalKey row.Actor.Principal,
                        row.CredentialBoundary)

                let! actors =
                    compareRows
                        connection
                        VerificationFinding.PeopleProjection
                        (fun ((actor: Actor), _, _) -> actor.ActorId)
                        identities
                        "SELECT actor_id,principal_kind,issuer,subject,enabled,display_name,contact,principal_key,credential_generation,credential_cutoff FROM claimgrind.actors ORDER BY actor_id"
                        (fun row ->
                            { Projections.actorRow row with
                                Profile = None
                            },
                            DatabaseSession.value<string> 7 row,
                            {
                                CredentialGeneration =
                                    DatabaseSession.value<int64> 8 row
                                    |> DatabaseSession.admitted Sequence.create
                                CredentialCutoff = DatabaseSession.instant 9 row
                            })
                        token

                match actors with
                | Error finding -> return Error finding
                | Ok() ->
                    let grants =
                        expected
                        |> Map.toSeq
                        |> Seq.collect (fun (id, row) ->
                            row.Grants
                            |> Map.toSeq
                            |> Seq.map (fun (grant, position) ->
                                (id, grant), ((id, grant), position)))
                        |> Map.ofSeq

                    let! checkedGrants =
                        compareRows
                            connection
                            VerificationFinding.PeopleProjection
                            fst
                            grants
                            "SELECT actor_id,role,case_id,granted_sequence,granted_effect_index FROM claimgrind.grants ORDER BY actor_id,role,case_id NULLS FIRST"
                            (fun row ->
                                let id, role, caseId = grant row

                                let scope =
                                    caseId
                                    |> Option.map Scope.Case
                                    |> Option.defaultValue Scope.Installation

                                let sequence =
                                    DatabaseSession.value<int64> 3 row
                                    |> DatabaseSession.admitted Sequence.create

                                let position =
                                    DatabaseSession.value<int> 4 row
                                    |> DatabaseSession.admitted (EffectPosition.create sequence)

                                (id,
                                 {
                                     ActorGrant.Role = role
                                     Scope = scope
                                 }),
                                position)
                            token

                    match checkedGrants with
                    | Error finding -> return Error finding
                    | Ok() ->
                        let profiles =
                            expected
                            |> Map.map (fun id row ->
                                id,
                                row.Actor.Profile,
                                row.DisplayNameSearch,
                                row.ContactSearch,
                                row.Revision)

                        return!
                            compareRows
                                connection
                                VerificationFinding.PeopleProfileProjection
                                (fun (id, _, _, _, _) -> id)
                                profiles
                                "SELECT actor_id,principal_kind,issuer,subject,enabled,display_name,contact,display_name_search,contact_search,revision,digest_email FROM claimgrind.actors ORDER BY actor_id"
                                (fun row ->
                                    let actor = Projections.actorRowWithDigest 10 row

                                    actor.ActorId,
                                    actor.Profile,
                                    DatabaseSession.optional<string> 7 row,
                                    DatabaseSession.optional<string> 8 row,
                                    (DatabaseSession.value<int64> 9 row
                                     |> DatabaseSession.admitted Revision.create))
                                token
        }

    let family
        connection
        (families: Result<Map<CaseId, FamilyProjectionDelta>, VerificationDivergence>)
        workIndexes
        token
        =
        task {
            let! work =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {WorkStorage.workColumns} FROM claimgrind.case_work")
                    [||]
                    token

            let! reminders =
                DatabaseSession.namedRows
                    connection
                    ($"SELECT {WorkStorage.reminderColumns} FROM claimgrind.reminders r")
                    [||]
                    token

            let! parties =
                DatabaseSession.namedRows
                    connection
                    ("SELECT " + PartyStorage.columns + " FROM claimgrind.case_parties")
                    [||]
                    token

            let! notes =
                DatabaseSession.namedRows
                    connection
                    ("SELECT " + NoteStorage.columns + NoteStorage.source)
                    [||]
                    token

            let! links = CaseLinkStorage.projections connection token

            return
                result {
                    let! work =
                        capture None VerificationFinding.CaseWorkProjection (fun () ->
                            work |> List.map WorkStorage.workRow)

                    let! reminders =
                        capture None VerificationFinding.CaseWorkProjection (fun () ->
                            reminders |> List.map WorkStorage.reminderRow)

                    let! notes =
                        capture None VerificationFinding.CaseNotesProjection (fun () ->
                            notes |> List.map NoteStorage.row)

                    let! expectedWork = Replay.workRows families
                    let! expectedReminders = Replay.reminderRows families
                    let! expectedNotes = Replay.noteRows families
                    let! expectedParties = Replay.partyRows families

                    let! parties =
                        capture None VerificationFinding.CasePartiesProjection (fun () ->
                            parties |> List.map PartyStorage.row)

                    do!
                        ProjectionVerification.rows
                            VerificationFinding.CasePartiesProjection
                            (fun (row: StoredParty) -> row.PartyId)
                            expectedParties
                            parties

                    do!
                        ProjectionVerification.rows
                            VerificationFinding.CaseNotesProjection
                            (fun (row: StoredNote) -> Note.id row.Note)
                            expectedNotes
                            notes

                    do!
                        ProjectionVerification.rows
                            VerificationFinding.CaseWorkProjection
                            (fun (row: StoredWork) -> row.CaseId)
                            expectedWork
                            work

                    do!
                        ProjectionVerification.rows
                            VerificationFinding.CaseWorkProjection
                            (fun (row: StoredReminder) -> row.ReminderId)
                            expectedReminders
                            reminders

                    let! expectedCases = families

                    let expectedLinks =
                        expectedCases
                        |> Map.values
                        |> Seq.collect _.Links
                        |> Seq.map (fun link -> link.Id, link)
                        |> Map.ofSeq

                    let! links =
                        capture None VerificationFinding.CaseWorkProjection (fun () ->
                            links |> List.map CaseLinkStorage.projection)

                    do!
                        ProjectionVerification.rows
                            VerificationFinding.CaseWorkProjection
                            (fun (row: LinkProjection) -> row.Id)
                            expectedLinks
                            links

                    let expectedIndexes =
                        expectedCases
                        |> Map.map (fun id row ->
                            id,
                            row.Index.Responsible,
                            row.Index.FollowUp,
                            row.Index.DeadlineDue,
                            row.Index.WorkSearchText)

                    return!
                        ProjectionVerification.rows
                            VerificationFinding.CaseWorkProjection
                            (fun (id, _, _, _, _) -> id)
                            expectedIndexes
                            workIndexes
                }
        }
