namespace ClaimGrind.Application.Reads

open System
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Storage

module internal CaseLinkStorage =
    let private identifier make index row =
        DatabaseSession.value<Guid> index row |> DatabaseSession.admitted make

    let private note index row =
        DatabaseSession.optional<string> index row
        |> Option.map (
            NoteText.parse
            >> Result.defaultWith (fun _ ->
                raise (RecordCorruptException "A related case note is invalid."))
        )

    let projection (row: obj array) : LinkProjection =
        let target =
            DatabaseSession.optional<Guid> 2 row
            |> Option.map (DatabaseSession.admitted CaseId.create)

        let note = note 5 row

        if target.IsNone && note.IsSome then
            raise (RecordCorruptException "An unavailable link retained a note.")

        {
            Id = identifier LinkId.create 0 row
            Source = identifier CaseId.create 1 row
            Revision =
                DatabaseSession.value<int64> 3 row |> DatabaseSession.admitted Revision.create
            Value =
                {
                    Removed = DatabaseSession.value<bool> 4 row
                    Content = target |> Option.map (fun target -> { Target = target; Note = note })
                }
        }

    let projections connection token =
        DatabaseSession.rows
            connection
            "SELECT link_id,source_case_id,target_case_id,revision,removed,note FROM claimgrind.case_links"
            [||]
            token

    let liveTargets (tx: ReadTx) ids =
        task {
            if List.isEmpty ids then
                return Set.empty
            else
                let! rows =
                    DatabaseSession.rows
                        tx.Connection
                        "SELECT case_id FROM claimgrind.cases WHERE case_id=ANY($1) AND snapshot IS NOT NULL"
                        [| box (ids |> List.map CaseId.value |> List.toArray) |]
                        tx.CancellationToken

                return rows |> List.map (identifier CaseId.create 0) |> Set.ofList
        }

    let visibleTargets tx principal ids =
        task {
            if List.isEmpty ids then
                return Set.empty
            else
                let! access = AccessReads.accessCases tx (principal, ids)

                let readable =
                    ids
                    |> List.filter (fun id ->
                        Access.can principal access Capability.ReadCase (Scope.Case id))

                return! liveTargets tx readable
        }

    let incoming (tx: ReadTx) principal visibility actor target =
        task {
            let source = CaseSelectionSql.visibility

            let parameters =
                CaseSelectionSql.visibilityParameters
                    visibility
                    actor
                    (Access.readRoles principal)
                    (Access.invalidRoles principal)

            let! rows =
                DatabaseSession.rows
                    tx.Connection
                    ($"SELECT l.link_id,c.case_id,c.case_reference,c.state,c.status,l.note,count(*) OVER() FROM claimgrind.case_links l JOIN claimgrind.cases c ON c.case_id=l.source_case_id JOIN claimgrind.ledger_effects e ON e.part_kind=$5 AND e.part_id=l.link_id AND e.revision=1 WHERE l.target_case_id=$6 AND NOT l.removed AND c.snapshot IS NOT NULL AND {source} ORDER BY e.operation_sequence DESC,e.effect_index DESC LIMIT $7")
                    (Array.append
                        parameters
                        [|
                            box (PartKind.token PartKind.Link)
                            box (CaseId.value target)
                            box RelatedCase.MaximumIncomingShown
                        |])
                    tx.CancellationToken

            let parse vocabulary value =
                Vocabulary.tryParse vocabulary value
                |> Option.defaultWith (fun () ->
                    raise (RecordCorruptException "Invalid related case state."))

            let items =
                rows
                |> List.map (fun row ->
                    {
                        RelatedCaseRead.Id = identifier LinkId.create 0 row
                        Case =
                            {
                                CaseId = identifier CaseId.create 1 row
                                Reference =
                                    DatabaseSession.value<string> 2 row
                                    |> CaseReference.parse
                                    |> Result.defaultWith (fun _ ->
                                        raise (
                                            RecordCorruptException
                                                "Invalid related case reference."
                                        ))
                                Lifecycle =
                                    DatabaseSession.value<string> 3 row
                                    |> parse Lifecycle.vocabulary
                                Status =
                                    DatabaseSession.optional<string> 4 row
                                    |> Option.map (parse CaseStatus.vocabulary)
                            }
                        Note = note 5 row
                        CanRemove = false
                    })

            return
                items,
                (rows
                 |> List.tryHead
                 |> Option.map (DatabaseSession.value<int64> 6)
                 |> Option.defaultValue 0L)
        }
